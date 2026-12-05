// Single-file portable launcher stub.
//
// The WinUI 3 payload cannot be loaded from a compressed single-file bundle because
// Windows App SDK ships native DLLs and PRI resources next to the apphost. This stub
// embeds the complete published folder as LauncherVI.Payload.zip and unpacks it once
// into %LOCALAPPDATA%\LauncherVI\portable\app-<build>, then starts the real launcher.
// It targets .NET Framework 4.x, which ships with supported Windows 10/11 releases.

using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace LauncherVI.Portable
{
    internal static class Program
    {
        private const string PayloadResource = "LauncherVI.Payload.zip";
        private const string AppFolderPrefix = "app-";
        internal const string DesktopRuntimeUrl =
            "https://builds.dotnet.microsoft.com/dotnet/WindowsDesktop/8.0.11/windowsdesktop-runtime-8.0.11-win-x64.exe";

        [STAThread]
        private static int Main(string[] args)
        {
            string baseDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LauncherVI",
                "portable");
            string buildId = Assembly.GetExecutingAssembly().ManifestModule.ModuleVersionId.ToString("N");
            string appDir = Path.Combine(baseDir, AppFolderPrefix + buildId);
            string exe = Path.Combine(appDir, "LauncherVI.exe");
            string ready = Path.Combine(appDir, ".ready");

            CleanupOldExtractions(baseDir, appDir);

            // The payload is self-contained, but the optional console host is not.
            // Keep the machine usable without a manual .NET 8 install: detect the
            // desktop runtime and fetch it once when missing.
            if (!HasDesktopRuntime8())
            {
                var prereq = new PrereqForm();
                try
                {
                    Application.Run(prereq);
                    if (!prereq.Succeeded)
                    {
                        MessageBox.Show(
                            "未能自动安装 .NET 8 桌面运行时。启动器主程序仍可运行，" +
                            "但运行日志控制台需要该运行库。\n\n" +
                            "可稍后从 https://dotnet.microsoft.com/download/dotnet/8.0 手动安装。",
                            "Launcher VI",
                            MessageBoxButtons.OK,
                            MessageBoxIcon.Warning);
                    }
                }
                finally
                {
                    prereq.Dispose();
                }
            }

            if (!File.Exists(exe) || !File.Exists(ready))
            {
                Directory.CreateDirectory(baseDir);
                using (var splash = new SplashForm())
                {
                    splash.RunExtraction(appDir, ready);
                    Application.Run(splash);
                    if (!splash.Succeeded)
                        return 1;
                }
            }

            try
            {
                var start = new ProcessStartInfo(exe);
                start.WorkingDirectory = appDir;
                start.UseShellExecute = false;
                if (args.Length > 0)
                    start.Arguments = string.Join(" ", Array.ConvertAll(args, QuoteArgument));
                Process.Start(start);
                return 0;
            }
            catch (Exception error)
            {
                MessageBox.Show(
                    "启动器启动失败：\n" + error.Message,
                    "Launcher VI",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
                return 1;
            }
        }

        internal static bool HasDesktopRuntime8()
        {
            string[] roots =
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
            };
            foreach (string root in roots)
            {
                if (string.IsNullOrEmpty(root))
                    continue;
                string shared = Path.Combine(root, "dotnet", "shared", "Microsoft.WindowsDesktop.App");
                if (!Directory.Exists(shared))
                    continue;
                foreach (string version in Directory.EnumerateDirectories(shared))
                {
                    if (Path.GetFileName(version).StartsWith("8.", StringComparison.Ordinal))
                        return true;
                }
            }
            return false;
        }

        private static void CleanupOldExtractions(string baseDir, string currentDir)
        {
            try
            {
                if (!Directory.Exists(baseDir))
                    return;

                string[] dirs = Directory.GetDirectories(baseDir, AppFolderPrefix + "*");
                Array.Sort(dirs, (a, b) =>
                    Directory.GetLastWriteTimeUtc(b).CompareTo(Directory.GetLastWriteTimeUtc(a)));

                int keptOld = 0;
                foreach (string dir in dirs)
                {
                    if (string.Equals(Path.GetFullPath(dir), Path.GetFullPath(currentDir),
                            StringComparison.OrdinalIgnoreCase))
                        continue;

                    // Keep the current build plus the newest previous extraction for rollback.
                    if (keptOld == 0)
                    {
                        keptOld++;
                        continue;
                    }

                    try
                    {
                        Directory.Delete(dir, true);
                    }
                    catch (IOException)
                    {
                        // A running old build can still hold files; retry on the next start.
                    }
                    catch (UnauthorizedAccessException)
                    {
                    }
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        internal static int RunInstaller(string path)
        {
            var start = new ProcessStartInfo(path, "/install /quiet /norestart")
            {
                UseShellExecute = true,
                Verb = "runas"
            };
            using (Process installer = Process.Start(start))
            {
                installer.WaitForExit();
                return installer.ExitCode;
            }
        }

        private static string QuoteArgument(string value)
        {
            if (value.Length == 0)
                return "\"\"";
            bool needsQuotes = value.IndexOfAny(new[] { ' ', '\t', '"' }) >= 0;
            if (!needsQuotes)
                return value;
            return "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
        }

        internal static void Extract(string destination, Action<int> progress)
        {
            string parent = Path.GetDirectoryName(destination);
            string temp = Path.Combine(parent, ".tmp-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp);
            try
            {
                using (Stream payload = Assembly.GetExecutingAssembly().GetManifestResourceStream(PayloadResource))
                {
                    if (payload == null)
                        throw new InvalidOperationException("The portable payload is missing from this executable.");
                    using (var archive = new ZipArchive(payload, ZipArchiveMode.Read))
                    {
                        long total = 0;
                        foreach (ZipArchiveEntry entry in archive.Entries)
                            total += entry.Length;
                        long done = 0;
                        int lastPercent = -1;
                        byte[] buffer = new byte[128 * 1024];
                        string root = Path.GetFullPath(temp) + Path.DirectorySeparatorChar;
                        foreach (ZipArchiveEntry entry in archive.Entries)
                        {
                            if (string.IsNullOrEmpty(entry.Name))
                                continue;
                            string relative = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
                            string target = Path.GetFullPath(Path.Combine(temp, relative));
                            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                                throw new InvalidDataException("The portable payload contains an invalid path.");
                            string directory = Path.GetDirectoryName(target);
                            if (!string.IsNullOrEmpty(directory))
                                Directory.CreateDirectory(directory);
                            using (Stream input = entry.Open())
                            using (var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None))
                            {
                                int read;
                                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                                {
                                    output.Write(buffer, 0, read);
                                    done += read;
                                    if (total > 0)
                                    {
                                        int percent = (int)(done * 100 / total);
                                        if (percent != lastPercent)
                                        {
                                            lastPercent = percent;
                                            if (progress != null)
                                                progress(percent);
                                        }
                                    }
                                }
                            }
                        }
                    }
                }

                if (Directory.Exists(destination))
                    Directory.Delete(destination, true);
                Directory.Move(temp, destination);
                File.WriteAllText(Path.Combine(destination, ".ready"), "ready");
            }
            catch
            {
                try { if (Directory.Exists(temp)) Directory.Delete(temp, true); } catch { }
                throw;
            }
        }
    }

    internal sealed class PrereqForm : Form
    {
        private readonly Label _status;

        internal bool Succeeded { get; private set; }

        internal PrereqForm()
        {
            Text = "Launcher VI";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(440, 148);
            BackColor = Color.FromArgb(16, 28, 39);
            ShowInTaskbar = true;
            TopMost = true;

            var title = new Label
            {
                Text = "Launcher VI",
                ForeColor = Color.FromArgb(244, 248, 251),
                Font = new Font("Segoe UI", 16F, FontStyle.Bold),
                AutoSize = true,
                Location = new Point(26, 22)
            };
            Controls.Add(title);

            _status = new Label
            {
                Text = "正在检查 .NET 8 桌面运行时…",
                ForeColor = Color.FromArgb(187, 203, 214),
                Font = new Font("Microsoft YaHei UI", 9F),
                AutoSize = true,
                Location = new Point(28, 66)
            };
            Controls.Add(_status);

            var bar = new ProgressBar
            {
                Minimum = 0,
                Maximum = 100,
                Value = 0,
                Location = new Point(28, 98),
                Size = new Size(384, 6),
                Style = ProgressBarStyle.Marquee,
                MarqueeAnimationSpeed = 24
            };
            Controls.Add(bar);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
#pragma warning disable 4014
            InstallAsync();
#pragma warning restore 4014
        }

        private async Task InstallAsync()
        {
            try
            {
                string work = Path.Combine(Path.GetTempPath(), "launcher-vi-prereq");
                Directory.CreateDirectory(work);
                string installer = Path.Combine(work, "windowsdesktop-runtime-8-win-x64.exe");
                if (!File.Exists(installer) || new FileInfo(installer).Length < 1024 * 1024)
                {
                    Report("正在下载 .NET 8 桌面运行时…");
                    ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                    using (var client = new WebClient())
                    {
                        client.DownloadProgressChanged += delegate(object sender, DownloadProgressChangedEventArgs args)
                        {
                            Report("正在下载 .NET 8 桌面运行时… " + args.ProgressPercentage + "%");
                        };
                        await client.DownloadFileTaskAsync(new Uri(Program.DesktopRuntimeUrl), installer);
                    }
                }

                Report("正在安装 .NET 8 桌面运行时…");
                int exitCode = await Task.Run(delegate { return Program.RunInstaller(installer); });
                if (exitCode != 0 && exitCode != 3010)
                    throw new InvalidOperationException("安装程序退出码 " + exitCode);
                if (!Program.HasDesktopRuntime8())
                    throw new InvalidOperationException("安装完成，但没有检测到 .NET 8 桌面运行时。");

                Succeeded = true;
                Close();
            }
            catch (Exception error)
            {
                MessageBox.Show(
                    "自动安装 .NET 8 桌面运行时失败：\n" + error.Message,
                    "Launcher VI",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
                Close();
            }
        }

        private void Report(string text)
        {
            if (IsDisposed || !IsHandleCreated)
                return;
            try
            {
                BeginInvoke(new Action(delegate
                {
                    if (!IsDisposed)
                        _status.Text = text;
                }));
            }
            catch (InvalidOperationException)
            {
            }
        }
    }

    internal sealed class SplashForm : Form
    {
        private readonly ProgressBar _bar;
        private readonly Label _status;
        private readonly Label _title;
        private string _destination;
        private string _readyFile;
        private bool _started;

        internal bool Succeeded { get; private set; }

        internal SplashForm()
        {
            Text = "Launcher VI";
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(440, 148);
            BackColor = Color.FromArgb(16, 28, 39);
            ShowInTaskbar = true;
            TopMost = true;

            _title = new Label();
            _title.Text = "Launcher VI";
            _title.ForeColor = Color.FromArgb(244, 248, 251);
            _title.Font = new Font("Segoe UI", 16F, FontStyle.Bold);
            _title.AutoSize = true;
            _title.Location = new Point(26, 22);
            Controls.Add(_title);

            _status = new Label();
            _status.Text = "正在准备运行文件…";
            _status.ForeColor = Color.FromArgb(187, 203, 214);
            _status.Font = new Font("Microsoft YaHei UI", 9F);
            _status.AutoSize = true;
            _status.Location = new Point(28, 66);
            Controls.Add(_status);

            _bar = new ProgressBar();
            _bar.Minimum = 0;
            _bar.Maximum = 100;
            _bar.Value = 0;
            _bar.Location = new Point(28, 98);
            _bar.Size = new Size(384, 6);
            _bar.Style = ProgressBarStyle.Continuous;
            Controls.Add(_bar);

            Shown += OnShown;
        }

        internal void RunExtraction(string destination, string readyFile)
        {
            _destination = destination;
            _readyFile = readyFile;
        }

        private void OnShown(object sender, EventArgs e)
        {
            if (_started)
                return;
            _started = true;
            string destination = _destination;
            Task.Run(delegate
            {
                try
                {
                    Program.Extract(destination, Report);
                    BeginInvoke(new Action(Finish));
                }
                catch (Exception error)
                {
                    BeginInvoke(new Action(delegate { Fail(error); }));
                }
            });
        }

        private void Report(int percent)
        {
            if (IsDisposed || !IsHandleCreated)
                return;
            try
            {
                BeginInvoke(new Action(delegate
                {
                    if (IsDisposed)
                        return;
                    _bar.Value = Math.Max(0, Math.Min(100, percent));
                    _status.Text = percent >= 100 ? "正在启动…" : "正在解压运行文件… " + percent + "%";
                }));
            }
            catch (InvalidOperationException)
            {
            }
        }

        private void Finish()
        {
            Succeeded = true;
            Close();
        }

        private void Fail(Exception error)
        {
            MessageBox.Show(
                "便携版准备失败：\n" + error.Message,
                "Launcher VI",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            Close();
        }
    }
}
