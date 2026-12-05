#Requires -Version 7.0
<#
.SYNOPSIS
    把本仓库镜像到自建 Forgejo（git.gtahub.st），并在发版时同步发布 release。

.DESCRIPTION
    目标站点：https://git.gtahub.st/   服务是 Forgejo 17.0.2（Gitea 1.22.0 API 兼容层）。
    令牌从 tools\secrets\gtahub.token 读（一行，不入库）；也可以用环境变量 GTAHUB_TOKEN 覆盖。
    Authorization 头用 token 方案（Bearer 也认，但脚本统一用 token）。

    -Action mirror   把 main 和所有 tag 推到 gtahub。幂等：已经一致时 git 自己报 up-to-date，
                     远端已存在的 tag 不会被覆盖（要覆盖显式加 -ForceTags）。
    -Action release  用 .preview\publish\ 里的安装包和 zip 在 gtahub 建 release。
                     tag 用 v<Version>；已有同名 release 时默认不重建（加 -Update 才改草稿/预发布标记）。
    -Action verify   只读排障：站点版本、令牌身份与 scope、仓库是否存在、远端 main 的 HEAD、tag 差异。

    令牌全程不进命令行、不进日志、不进 .git/config：git 走一次性 GIT_ASKPASS（临时文件里只有
    $env:GTAHUB_TOKEN 这个变量名），并且每个 git 调用都带 -c credential.helper= 关掉系统凭据助手。

    走代理时用 -Proxy http://127.0.0.1:7890（本机直连也能通，只是慢一点）。

.EXAMPLE
    pwsh -NoProfile -File tools\sync-gtahub.ps1 -Action verify

.EXAMPLE
    pwsh -NoProfile -File tools\sync-gtahub.ps1 -Action mirror -Proxy http://127.0.0.1:7890

.EXAMPLE
    pwsh -NoProfile -File tools\sync-gtahub.ps1 -Action mirror -DryRun      # 只看会推什么

.EXAMPLE
    pwsh -NoProfile -File tools\sync-gtahub.ps1 -Action release -Version 0.1.2.3

.NOTES
    远端仓库默认 KitamaruRamito/LauncherVI。仓库不存在时本脚本不会擅自创建，
    除非显式加 -CreateRepo（这一步需要人工确认过再跑）。
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true, Position = 0)]
    [ValidateSet('mirror', 'release', 'verify')]
    [string]$Action,

    # release 用：四段版本号，决定包名（LauncherVI-Setup-0.2.0.1.exe / LauncherVI-0.2.0.1.zip）
    [string]$Version = '',

    # release 用：发布标签，决定 tag 与显示名（例 0.2.0-alpha.1 → tag v0.2.0-alpha.1）。
    # 留空 = 与 -Version 相同。两者分开是因为包名必须是四段（更新助手按正则校验），
    # 而给人看的标签带预发布后缀。
    [string]$Label = '',

    [string]$Owner = 'KitamaruRamito',
    [string]$RepoName = 'LauncherVI',
    [string]$HostUrl = 'https://git.gtahub.st',

    # 走代理：http://127.0.0.1:7890；留空 = 直连
    [string]$Proxy = '',

    # 令牌文件；留空 = tools\secrets\gtahub.token
    [string]$TokenFile = '',

    # release 内容：标题、正文（留空自动生成）
    [string]$Title = '',
    [string]$Body = '',
    [string]$ChangelogFile = '',

    # 只读：只打印计划，不做任何写操作（mirror 用 git --dry-run，release 只打印）
    [switch]$DryRun,

    # 明确允许创建远端仓库（默认关，仓库不存在就报错停下）
    [switch]$CreateRepo,
    # 新建仓库的可见性
    [ValidateSet('private', 'public')]
    [string]$Visibility = 'private',

    # release 标记：默认按版本号自动判定预发布
    [switch]$Draft,
    [switch]$Prerelease,
    [switch]$Stable,
    # 已存在同名 release 时更新它的标记与文案
    [switch]$Update,
    # 不把 manifest.json 作为附件
    [switch]$NoManifest,
    # 产物不全也发（默认缺 setup 或 zip 就停下）
    [switch]$AllowPartial,

    # tag 已经存在但指向别的提交时，允许强推 tag
    [switch]$ForceTags,
    # 顺带推其它本地分支（默认只推 main）
    [switch]$AllBranches,

    [int]$Attempts = 5
)

$ErrorActionPreference = 'Stop'

# ── 路径 ────────────────────────────────────────────────────────────────────
$root = Split-Path $PSScriptRoot -Parent
$publish = Join-Path (Split-Path $root -Parent) '.preview\publish'
$apiBase = $HostUrl.TrimEnd('/')
$hostName = ([uri]$apiBase).Host
$repoSlug = "$Owner/$RepoName"
$remoteUrl = "https://$Owner@$hostName/$repoSlug.git"

# ── 令牌 ────────────────────────────────────────────────────────────────────
# 只在这个进程的内存和 GTAHUB_TOKEN 环境变量里存在；任何日志都只写 <token>。
if (-not $TokenFile) { $TokenFile = Join-Path $PSScriptRoot 'secrets\gtahub.token' }
if (-not (Test-Path -LiteralPath $TokenFile)) {
    throw "没有找到令牌文件：$TokenFile（一行，不要换行符之外的任何东西）"
}
$token = (Get-Content -LiteralPath $TokenFile -Raw).Trim()
if ($env:GTAHUB_TOKEN) { $token = $env:GTAHUB_TOKEN.Trim() }
if (-not $token) { throw "令牌是空的：$TokenFile" }
$env:GTAHUB_TOKEN = $token

# ── 代理 / 环境 ─────────────────────────────────────────────────────────────
$proxyCfg = if ($Proxy) { $Proxy } else { '' }
if ($Proxy) {
    $env:HTTP_PROXY = $Proxy
    $env:HTTPS_PROXY = $Proxy
}
else {
    Remove-Item Env:\HTTP_PROXY -ErrorAction SilentlyContinue
    Remove-Item Env:\HTTPS_PROXY -ErrorAction SilentlyContinue
}
$env:GIT_TERMINAL_PROMPT = '0'
$env:GCM_INTERACTIVE = 'never'

$askpassPath = $null

function Write-Step([string]$text) { Write-Host "==> $text" }
function Write-Ok([string]$text) { Write-Host "    OK   $text" }
function Write-Warn([string]$text) { Write-Host "    注意 $text" -ForegroundColor Yellow }
function Write-Fail([string]$text) { Write-Host "    失败 $text" -ForegroundColor Red }

# ── git 一次性凭据：临时 askpass，文件里只有变量名，没有令牌本体 ────────────
function New-AskPass {
    $dir = Join-Path ([IO.Path]::GetTempPath()) ('gtahub-askpass-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    $pwshPath = Join-Path $PSHOME 'pwsh.exe'
    if (-not (Test-Path -LiteralPath $pwshPath)) { $pwshPath = 'pwsh' }
    $invoke = '"{0}" -NoProfile -NonInteractive -ExecutionPolicy Bypass -Command "[Console]::Out.Write($env:GTAHUB_TOKEN)"' -f $pwshPath
    $bat = '@echo off' + "`r`n" + $invoke
    $batPath = Join-Path $dir 'askpass.cmd'
    Set-Content -LiteralPath $batPath -Value $bat -Encoding ASCII
    return @{ Dir = $dir; File = $batPath }
}

function Invoke-Git {
    param(
        [Parameter(Mandatory = $true)][string[]]$GitArgs,
        [switch]$AllowFail
    )
    $common = @('-c', 'credential.helper=', '-c', "http.proxy=$proxyCfg", '-c', "https.proxy=$proxyCfg")
    $oldAskpass = $env:GIT_ASKPASS
    $env:GIT_ASKPASS = $askpassPath
    try {
        $output = & git -C $root @common @GitArgs 2>&1
        $code = $LASTEXITCODE
    }
    finally {
        $env:GIT_ASKPASS = $oldAskpass
    }
    $text = ($output | ForEach-Object { "$_" }) -join "`n"
    if ($code -ne 0 -and -not $AllowFail) {
        throw "git $($GitArgs -join ' ') 退出码 $code`n$text"
    }
    return [pscustomobject]@{ Code = $code; Text = $text }
}

# ── API ─────────────────────────────────────────────────────────────────────
function Get-ApiMessage([string]$raw) {
    if (-not $raw) { return '' }
    try {
        $o = $raw | ConvertFrom-Json
        $m = $o.message
        if ($m -is [array]) { $m = ($m | ForEach-Object { "$_" }) -join '; ' }
        if ($m) { return "$m" }
    }
    catch { }
    $flat = ($raw -replace '\s+', ' ').Trim()
    if ($flat.Length -gt 300) { $flat = $flat.Substring(0, 300) + '…' }
    return $flat
}

# 注意：失败时只回状态码和响应体里的 message，绝不 dump 请求头（请求头里有令牌）。
function Invoke-GtahubApi {
    param(
        [ValidateSet('GET', 'POST', 'PATCH', 'DELETE')][string]$Method = 'GET',
        [Parameter(Mandatory = $true)][string]$Path,
        $Body = $null,
        [switch]$AllowFail
    )
    $uri = "$apiBase$Path"
    $headers = @{ Authorization = "token $token"; Accept = 'application/json' }
    $lastStatus = 0
    $lastMessage = ''
    for ($attempt = 1; $attempt -le $Attempts; $attempt++) {
        try {
            $p = @{
                Uri                = $uri
                Method             = $Method
                Headers            = $headers
                TimeoutSec         = 120
                SkipHttpErrorCheck = $true
            }
            if ($null -ne $Body) {
                $p.Body = ($Body | ConvertTo-Json -Compress -Depth 8)
                $p.ContentType = 'application/json; charset=utf-8'
            }
            $r = Invoke-WebRequest @p
            $lastStatus = [int]$r.StatusCode
            $lastMessage = Get-ApiMessage $r.Content
            if ($lastStatus -ge 200 -and $lastStatus -lt 300) {
                $data = $null
                if ($r.Content) {
                    try { $data = $r.Content | ConvertFrom-Json } catch { $data = $r.Content }
                }
                return [pscustomobject]@{ Ok = $true; Status = $lastStatus; Data = $data }
            }
            # 4xx 是确定性的，重试没意义
            if ($lastStatus -lt 500) {
                return [pscustomobject]@{ Ok = $false; Status = $lastStatus; Message = $lastMessage; Data = $null }
            }
            Write-Host ("    第 {0}/{1} 次 HTTP {2}：{3}" -f $attempt, $Attempts, $lastStatus, $lastMessage)
        }
        catch {
            $lastMessage = $_.Exception.Message
            Write-Host ("    第 {0}/{1} 次异常：{2}" -f $attempt, $Attempts, $lastMessage)
        }
        if ($attempt -lt $Attempts) { Start-Sleep -Seconds ([math]::Min(20, 2 * $attempt)) }
    }
    if ($AllowFail) { return [pscustomobject]@{ Ok = $false; Status = $lastStatus; Message = $lastMessage; Data = $null } }
    throw "请求失败：$Method $Path -> HTTP $lastStatus $lastMessage"
}

function Invoke-GtahubUpload {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)][string]$File
    )
    $uri = "$apiBase$Path"
    $headers = @{ Authorization = "token $token"; Accept = 'application/json' }
    $lastStatus = 0
    $lastMessage = ''
    for ($attempt = 1; $attempt -le $Attempts; $attempt++) {
        try {
            $r = Invoke-WebRequest -Uri $uri -Method POST -Headers $headers -InFile $File `
                -ContentType 'application/octet-stream' -TimeoutSec 1800 -SkipHttpErrorCheck
            $lastStatus = [int]$r.StatusCode
            $lastMessage = Get-ApiMessage $r.Content
            if ($lastStatus -ge 200 -and $lastStatus -lt 300) {
                $data = $null
                if ($r.Content) { try { $data = $r.Content | ConvertFrom-Json } catch { $data = $r.Content } }
                return [pscustomobject]@{ Ok = $true; Status = $lastStatus; Message = ''; Data = $data }
            }
            if ($lastStatus -lt 500) {
                return [pscustomobject]@{ Ok = $false; Status = $lastStatus; Message = $lastMessage; Data = $null }
            }
            Write-Host ("    第 {0}/{1} 次 HTTP {2}：{3}" -f $attempt, $Attempts, $lastStatus, $lastMessage)
        }
        catch {
            $lastMessage = $_.Exception.Message
            Write-Host ("    第 {0}/{1} 次异常：{2}" -f $attempt, $Attempts, $lastMessage)
        }
        if ($attempt -lt $Attempts) { Start-Sleep -Seconds ([math]::Min(20, 2 * $attempt)) }
    }
    return [pscustomobject]@{ Ok = $false; Status = $lastStatus; Message = $lastMessage; Data = $null }
}

# ── 公共：站点/身份 ─────────────────────────────────────────────────────────
function Get-SiteInfo {
    $ver = Invoke-GtahubApi -Path '/api/v1/version' -AllowFail
    if (-not $ver.Ok) { throw "连不上 $apiBase/api/v1/version（HTTP $($ver.Status)）。代理/网络先看一眼。" }
    $me = Invoke-GtahubApi -Path '/api/v1/user' -AllowFail
    if (-not $me.Ok) {
        switch ($me.Status) {
            401 { throw "令牌无效或已过期（HTTP 401）。换一份 tools\secrets\gtahub.token。" }
            403 { throw "令牌没有权限（HTTP 403）。" }
            default { throw "读 /api/v1/user 失败（HTTP $($me.Status)）：$($me.Message)" }
        }
    }
    return [pscustomobject]@{ Version = $ver.Data.version; Login = $me.Data.login; User = $me.Data }
}

function Get-TokenScopes([string]$login) {
    $r = Invoke-GtahubApi -Path "/api/v1/users/$login/tokens" -AllowFail
    if (-not $r.Ok -or -not $r.Data) { return @() }
    $scopes = @()
    foreach ($t in @($r.Data)) { if ($t.scopes) { $scopes += @($t.scopes) } }
    return ($scopes | Sort-Object -Unique)
}

function Get-RemoteRepo {
    $r = Invoke-GtahubApi -Path "/api/v1/repos/$repoSlug" -AllowFail
    if ($r.Ok) { return $r.Data }
    return $null
}

function Ensure-RemoteRepo([switch]$Quiet) {
    $repo = Get-RemoteRepo
    if ($repo) { return $repo }
    if (-not $CreateRepo) {
        throw "远端仓库 $repoSlug 不存在。`n" +
        "   建它是一条明确的动作，本脚本默认不动手：确认过再加 -CreateRepo 重跑，" +
        "或者在 $apiBase 网页上手动建一个空仓库（不要勾初始 README，否则首次 push 要 rebase）。"
    }
    Write-Step "创建远端仓库 $repoSlug（$Visibility）"
    if ($DryRun) {
        Write-Host "    [dry-run] POST /api/v1/user/repos"
        return $null
    }
    $body = @{
        name           = $RepoName
        description    = 'LauncherVI'
        private        = ($Visibility -eq 'private')
        auto_init      = $false
        default_branch = 'main'
    }
    $r = Invoke-GtahubApi -Method POST -Path '/api/v1/user/repos' -Body $body
    Write-Ok "已创建 $($r.Data.full_name)（default_branch=$($r.Data.default_branch)）"
    return $r.Data
}

function Format-Size([int64]$bytes) {
    if ($bytes -ge 1GB) { return ('{0:N2} GB' -f ($bytes / 1GB)) }
    if ($bytes -ge 1MB) { return ('{0:N2} MB' -f ($bytes / 1MB)) }
    if ($bytes -ge 1KB) { return ('{0:N1} KB' -f ($bytes / 1KB)) }
    return "$bytes B"
}

# ── Action: verify ──────────────────────────────────────────────────────────
function Invoke-Verify {
    $problems = 0
    Write-Step "站点 $apiBase"
    $site = Get-SiteInfo
    Write-Ok "版本 $($site.Version)"
    Write-Ok "身份 $($site.Login)（id=$($site.User.id) is_admin=$($site.User.is_admin) restricted=$($site.User.restricted)）"

    Write-Step '令牌能力'
    $scopes = Get-TokenScopes $site.Login
    if ($scopes.Count -gt 0) {
        Write-Ok ("scope: " + ($scopes -join ', '))
        if ($scopes -notcontains 'write:repository') {
            Write-Fail '缺少 write:repository —— 建仓库 / 建 release / push 都会失败'
            $problems++
        }
        else {
            Write-Ok 'write:repository 在 —— 建 release 与 push 都够用'
        }
    }
    else {
        Write-Warn '没读到 scope（老版本或接口被限制），跳过这项检查'
    }
    if ($site.User.restricted) {
        Write-Warn '账号是 restricted，可能不能建仓库'
        $problems++
    }

    Write-Step '仓库'
    $repo = Get-RemoteRepo
    if ($repo) {
        Write-Ok "$repoSlug 存在（default_branch=$($repo.default_branch) private=$($repo.private) size=$($repo.size) KB empty=$($repo.empty)）"
    }
    else {
        Write-Fail "$repoSlug 不存在（还没有远端仓库，mirror 会直接停下）"
        $problems++
    }

    Write-Step 'HTTP git 与附件设置'
    $cfg = Invoke-GtahubApi -Path '/api/v1/settings/repository' -AllowFail
    if ($cfg.Ok) {
        Write-Ok "http_git_disabled=$($cfg.Data.http_git_disabled) lfs_disabled=$($cfg.Data.lfs_disabled) mirrors_disabled=$($cfg.Data.mirrors_disabled)"
        if ($cfg.Data.http_git_disabled) { Write-Warn 'HTTP git 被关掉了，HTTPS push 走不通'; $problems++ }
    }
    $att = Invoke-GtahubApi -Path '/api/v1/settings/attachment' -AllowFail
    if ($att.Ok) {
        Write-Warn ("附件白名单（这是 issue 附件的设置，release 附件用的是另一份 [repository.release] ALLOWED_TYPES，接口看不到）：{0}" -f $att.Data.allowed_types)
    }

    if ($repo) {
        Write-Step '远端分支与 tag'
        $ls = Invoke-Git -GitArgs @('ls-remote', $remoteUrl, 'refs/heads/*', 'refs/tags/*') -AllowFail
        if ($ls.Code -ne 0) {
            Write-Fail "ls-remote 失败：$($ls.Text)"
            $problems++
        }
        else {
            $remoteHead = ''
            $remoteTags = @{}
            foreach ($line in ($ls.Text -split "`n")) {
                if ($line -match '^([0-9a-f]{40})\s+(.+)$') {
                    $sha = $Matches[1]; $ref = $Matches[2].Trim()
                    if ($ref -eq 'refs/heads/main') { $remoteHead = $sha }
                    if ($ref -like 'refs/tags/*' -and $ref -notlike 'refs/tags/*^{}') { $remoteTags[$ref.Substring(10)] = $sha }
                }
            }
            $localHead = (& git -C $root rev-parse refs/heads/main).Trim()
            if ($remoteHead) {
                if ($remoteHead -eq $localHead) { Write-Ok "remote main = local main = $($localHead.Substring(0,10))" }
                else {
                    Write-Warn "remote main $($remoteHead.Substring(0,10)) != local main $($localHead.Substring(0,10))（还没镜像过去）"
                }
            }
            else {
                Write-Warn '远端还没有 main 分支'
            }
            $localTags = @(& git -C $root tag --list)
            $missing = @($localTags | Where-Object { -not $remoteTags.ContainsKey($_) })
            Write-Ok ("本地 tag {0} 个，远端 {1} 个，未同步 {2} 个{3}" -f $localTags.Count, $remoteTags.Count, $missing.Count,
                $(if ($missing.Count) { '：' + ($missing -join ', ') } else { '' }))
            $extra = @($remoteTags.Keys | Where-Object { $localTags -notcontains $_ })
            if ($extra.Count) { Write-Warn ("远端多出来的 tag：" + ($extra -join ', ')) }
        }
    }

    Write-Host ''
    if ($problems -eq 0) {
        Write-Host "结论：一切就绪，可以 pwsh -NoProfile -File tools\sync-gtahub.ps1 -Action mirror"
        return 0
    }
    Write-Host "结论：有 $problems 项需要处理，先看上面的「失败 / 注意」。"
    return 1
}

# ── Action: mirror ──────────────────────────────────────────────────────────
function Invoke-Mirror {
    Write-Step "站点 $apiBase"
    $site = Get-SiteInfo
    Write-Ok "版本 $($site.Version)，身份 $($site.Login)"

    Write-Step '检查远端仓库'
    if ($DryRun -and -not (Get-RemoteRepo)) {
        Write-Warn "远端仓库 $repoSlug 不存在（dry-run 不建）"
        if (-not $CreateRepo) {
            Write-Host ''
            Write-Host "结论：dry-run 结束。真跑之前需要先确认：$apiBase 上要建 $repoSlug（-CreateRepo 或网页手工建空仓库）。"
            return 0
        }
    }
    else {
        $repo = Ensure-RemoteRepo
        if ($repo) { Write-Ok "$($repo.full_name) default_branch=$($repo.default_branch) private=$($repo.private)" }
    }

    $localHead = (& git -C $root rev-parse refs/heads/main).Trim()
    $dryTag = if ($DryRun) { '（dry-run）' } else { '' }
    $gitArgs0 = @()
    if ($DryRun) { $gitArgs0 += '--dry-run' }

    Write-Step "推 main（$($localHead.Substring(0,10))）$dryTag"
    $push = Invoke-Git -GitArgs (@('push', '--porcelain') + $gitArgs0 + @($remoteUrl, 'refs/heads/main:refs/heads/main')) -AllowFail
    if ($push.Code -ne 0) {
        Write-Fail $push.Text
        Write-Host ''
        Write-Host '结论：推 main 失败。常见原因：令牌没有 write:repository、仓库是别人的、或站点拒绝了 force 之外的更新。'
        return 1
    }
    foreach ($line in ($push.Text -split "`n")) {
        if ($line -match '^[ =!*+-]\s+\S+\s+\S+:\S+\s+\[(.+)\]$') { Write-Ok $Matches[0] }
        elseif ($line -match 'Everything up-to-date') { Write-Ok 'Everything up-to-date（远端已经一致）' }
    }

    Write-Step '推 tag'
    $tagList = @(& git -C $root tag --list)
    if ($tagList.Count -eq 0) {
        Write-Ok '本地没有 tag，跳过'
    }
    else {
        $tagArgs = @('push', '--porcelain') + $gitArgs0 + @($remoteUrl, '--tags')
        if ($ForceTags) { $tagArgs = @('push', '--porcelain', '--force') + $gitArgs0 + @($remoteUrl, '--tags') }
        $pushTags = Invoke-Git -GitArgs $tagArgs -AllowFail
        if ($pushTags.Code -ne 0) {
            Write-Fail $pushTags.Text
            if ($pushTags.Text -match 'rejected|already exists') {
                Write-Warn '某个 tag 远端已存在且指向别的提交；确认要覆盖再加 -ForceTags'
            }
            return 1
        }
        $tagMoved = $false
        foreach ($line in ($pushTags.Text -split "`n")) {
            if ($line -match 'Everything up-to-date') { Write-Ok 'tag 全部已在远端' }
            elseif ($line -match '\[(new|updated|rejected|no change|forced update)[^\]]*\]') { Write-Ok $line.Trim(); $tagMoved = $true }
        }
        if (-not $tagMoved -and $pushTags.Text -notmatch 'Everything up-to-date') {
            Write-Ok (($pushTags.Text -split "`n" | Select-Object -Last 4) -join ' | ')
        }
    }

    if ($AllBranches) {
        Write-Step '推其它本地分支'
        $pushBranches = Invoke-Git -GitArgs (@('push', '--porcelain') + $gitArgs0 + @($remoteUrl, 'refs/heads/*:refs/heads/*')) -AllowFail
        if ($pushBranches.Code -ne 0) { Write-Fail $pushBranches.Text; return 1 }
        Write-Ok '已同步'
    }

    if (-not $DryRun) {
        Write-Step '回读远端'
        $ls = Invoke-Git -GitArgs @('ls-remote', $remoteUrl, 'refs/heads/main') -AllowFail
        if ($ls.Code -eq 0 -and $ls.Text -match '^([0-9a-f]{40})') {
            $remoteHead = $Matches[1]
            if ($remoteHead -eq $localHead) { Write-Ok "远端 main = $($remoteHead.Substring(0,10))，与本地一致" }
            else { Write-Fail "远端 main $($remoteHead.Substring(0,10)) 与本地 $($localHead.Substring(0,10)) 不一致" ; return 1 }
        }
        else {
            Write-Fail "回读失败：$($ls.Text)"
            return 1
        }
    }

    Write-Host ''
    Write-Host ("结论：{0} 已镜像到 {1}（main + {2} 个 tag）" -f $repoSlug, $apiBase, $tagList.Count)
    if ($DryRun) { Write-Host '（这是 dry-run，远端没有任何改动）' }
    return 0
}

# ── Action: release ─────────────────────────────────────────────────────────
function Invoke-Release {
    if (-not $Version) { throw "-Action release 需要 -Version，例如 -Version 0.1.2.3" }
    # 标签优先：tag 用发布标签，包名/清单仍用四段版本。
    $tagName = "v" + $(if ($Label) { $Label } else { $Version })

    $setup = Join-Path $publish "setup\LauncherVI-Setup-$Version.exe"
    $zip = Join-Path $publish "feed\LauncherVI-$Version.zip"
    $manifest = Join-Path $publish 'feed\manifest.json'
    $wanted = @()
    if (Test-Path -LiteralPath $setup) { $wanted += [pscustomobject]@{ Name = "LauncherVI-Setup-$Version.exe"; Path = $setup } }
    if (Test-Path -LiteralPath $zip) { $wanted += [pscustomobject]@{ Name = "LauncherVI-$Version.zip"; Path = $zip } }
    if (-not $NoManifest -and (Test-Path -LiteralPath $manifest)) { $wanted += [pscustomobject]@{ Name = 'manifest.json'; Path = $manifest } }

    if ($wanted.Count -eq 0) {
        throw "在 $publish 里找不到 $Version 的任何产物（setup\LauncherVI-Setup-$Version.exe / feed\LauncherVI-$Version.zip）。先跑 tools\build-installer.ps1。"
    }
    $missing = @()
    if (-not (Test-Path -LiteralPath $setup)) { $missing += $setup }
    if (-not (Test-Path -LiteralPath $zip)) { $missing += $zip }
    if ($missing.Count -and -not $AllowPartial) {
        throw ("产物不全，不建 release：`n    " + ($missing -join "`n    ") +
            "`n    先跑 tools\build-installer.ps1 -Version $Version；确实只想发一部分再加 -AllowPartial。")
    }

    $isPre = $false
    if ($Stable) { $isPre = $false }
    elseif ($Prerelease) { $isPre = $true }
    else { $isPre = ($Version -match '-') }
    $isDraft = [bool]$Draft
    # 标题用标签（给人看），包名仍用四段版本。
    $displayName = if ($Label) { $Label } else { $Version }
    $releaseTitle = if ($Title) { $Title } else { "LauncherVI $displayName" }

    Write-Step "站点 $apiBase"
    $site = Get-SiteInfo
    Write-Ok "版本 $($site.Version)，身份 $($site.Login)"

    Write-Step '检查远端仓库'
    $repo = Get-RemoteRepo
    if (-not $repo) {
        if (-not $DryRun) { throw "远端仓库 $repoSlug 不存在，先跑 -Action mirror。" }
        Write-Warn "远端仓库 $repoSlug 还不存在（dry-run 继续打印计划）"
    }
    else {
        Write-Ok "$($repo.full_name) default_branch=$($repo.default_branch)"
    }

    # tag：本地有就用本地；没有就让 Forgejo 在 main 上建
    $localTag = (& git -C $root tag --list $tagName)
    $targetCommitish = (& git -C $root rev-parse refs/heads/main).Trim()
    if ($localTag) {
        $tagSha = (& git -C $root rev-parse "refs/tags/$tagName^{commit}").Trim()
        Write-Ok "本地 tag $tagName -> $($tagSha.Substring(0,10))"
        if ($tagSha -ne $targetCommitish) { Write-Warn "tag 不在 main 的 HEAD 上（main=$($targetCommitish.Substring(0,10))）" }
    }
    else {
        Write-Warn "本地没有 tag $tagName，会让 gtahub 在 main（$($targetCommitish.Substring(0,10))）上新建这个 tag"
    }

    if ($missing.Count) {
        Write-Warn ("-AllowPartial：缺产物照样发（不会作为附件）：" + ($missing -join '；'))
    }

    $releaseBody = $Body
    if (-not $releaseBody -and $ChangelogFile -and (Test-Path -LiteralPath $ChangelogFile)) {
        $releaseBody = (Get-Content -LiteralPath $ChangelogFile -Raw).Trim()
    }
    if (-not $releaseBody) {
        $lines = @("LauncherVI $Version", '', '自动构建产物：')
        foreach ($w in $wanted) {
            $lines += ("- {0}（{1}）" -f $w.Name, (Format-Size (Get-Item -LiteralPath $w.Path).Length))
        }
        $releaseBody = ($lines -join "`n")
    }

    Write-Step ("release 计划：tag=$tagName title=$releaseTitle draft=$isDraft prerelease=$isPre")
    foreach ($w in $wanted) {
        Write-Host ("    附件 {0}  {1}" -f $w.Name, (Format-Size (Get-Item -LiteralPath $w.Path).Length))
    }
    if ($DryRun) {
        Write-Host '    [dry-run] POST /api/v1/repos/{owner}/{repo}/releases 然后逐个 POST .../releases/{id}/assets?name=...'
        Write-Host ''
        Write-Host "结论：dry-run 结束，未创建任何 release。"
        return 0
    }

    # 已存在同名 release？
    $existing = Invoke-GtahubApi -Path "/api/v1/repos/$repoSlug/releases/tags/$tagName" -AllowFail
    $release = $null
    if ($existing.Ok) {
        $release = $existing.Data
        Write-Ok "release 已存在（id=$($release.id)），不新建"
        if ($Update) {
            $patch = @{ name = $releaseTitle; body = $releaseBody; draft = $isDraft; prerelease = $isPre }
            $patched = Invoke-GtahubApi -Method PATCH -Path "/api/v1/repos/$repoSlug/releases/$($release.id)" -Body $patch
            $release = $patched.Data
            Write-Ok '已按本次参数更新标记与文案'
        }
    }
    else {
        Write-Step '创建 release'
        $createBody = @{
            tag_name         = $tagName
            target_commitish = $targetCommitish
            name             = $releaseTitle
            body             = $releaseBody
            draft            = $isDraft
            prerelease       = $isPre
        }
        $created = Invoke-GtahubApi -Method POST -Path "/api/v1/repos/$repoSlug/releases" -Body $createBody
        $release = $created.Data
        Write-Ok "已创建 release id=$($release.id)  $($apiBase)/$repoSlug/releases/tag/$tagName"
    }

    # 附件：先看已有的，按名字跳过
    Write-Step '上传附件'
    $already = @()
    $list = Invoke-GtahubApi -Path "/api/v1/repos/$repoSlug/releases/$($release.id)/assets" -AllowFail
    if ($list.Ok -and $list.Data) { $already = @($list.Data | ForEach-Object { $_.name }) }

    $uploaded = @()
    $skipped = @()
    $rejected = @()
    foreach ($w in $wanted) {
        if ($already -contains $w.Name) {
            Write-Ok "$($w.Name) 已在（跳过，幂等）"
            $skipped += $w.Name
            continue
        }
        $encoded = [uri]::EscapeDataString($w.Name)
        Write-Host ("    上传 {0}（{1}）" -f $w.Name, (Format-Size (Get-Item -LiteralPath $w.Path).Length))
        $res = Invoke-GtahubUpload -Path "/api/v1/repos/$repoSlug/releases/$($release.id)/assets?name=$encoded" -File $w.Path
        if ($res.Ok) {
            Write-Ok "$($w.Name) -> 附件 id=$($res.Data.id)"
            $uploaded += $w.Name
        }
        elseif ($res.Status -eq 400) {
            Write-Fail "$($w.Name) 被拒（HTTP 400）：$($res.Message)"
            if ($w.Name -match '\.exe$') {
                Write-Warn 'site 的 [repository.release] ALLOWED_TYPES 多半没放行 exe（接口看不到这项设置，只能撞）。'
                Write-Warn '要么让管理员把 exe 加进 app.ini，要么这个版本只发 zip + manifest（zip 里就是同一套文件）。'
            }
            $rejected += $w.Name
        }
        elseif ($res.Status -eq 413) {
            Write-Fail "$($w.Name) 超出配额（HTTP 413）：$($res.Message)"
            $rejected += $w.Name
        }
        else {
            Write-Fail "$($w.Name) 上传失败（HTTP $($res.Status)）：$($res.Message)"
            $rejected += $w.Name
        }
    }

    Write-Host ''
    Write-Host ("release : $($apiBase)/$repoSlug/releases/tag/$tagName")
    Write-Host ("tag     : $tagName   draft=$isDraft prerelease=$isPre")
    Write-Host ("新上传  : " + $(if ($uploaded.Count) { $uploaded -join ', ' } else { '（无）' }))
    Write-Host ("已存在  : " + $(if ($skipped.Count) { $skipped -join ', ' } else { '（无）' }))
    Write-Host ("被拒    : " + $(if ($rejected.Count) { $rejected -join ', ' } else { '（无）' }))
    if ($rejected.Count) {
        Write-Host ''
        Write-Host "结论：release 建好了，但有 $($rejected.Count) 个附件没上去（见上）。"
        return 2
    }
    Write-Host ''
    Write-Host "结论：release $tagName 已发布，附件齐了。"
    return 0
}

# ── main ────────────────────────────────────────────────────────────────────
$exitCode = 1
$ask = $null
try {
    if (-not (Get-Command git -ErrorAction SilentlyContinue)) { throw '找不到 git.exe' }
    $ask = New-AskPass
    $askpassPath = $ask.File

    switch ($Action) {
        'verify' { $exitCode = Invoke-Verify }
        'mirror' { $exitCode = Invoke-Mirror }
        'release' { $exitCode = Invoke-Release }
    }
}
catch {
    Write-Host ''
    Write-Fail $_.Exception.Message
    $exitCode = 1
}
finally {
    if ($ask) { Remove-Item -LiteralPath $ask.Dir -Recurse -Force -ErrorAction SilentlyContinue }
    # 令牌只活在这个进程里，到这里就抹掉
    Remove-Item Env:\GTAHUB_TOKEN -ErrorAction SilentlyContinue
    Remove-Item Env:\GIT_ASKPASS -ErrorAction SilentlyContinue
    $token = $null
}
exit $exitCode
