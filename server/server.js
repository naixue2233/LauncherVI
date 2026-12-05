'use strict';

const crypto = require('node:crypto');
const fs = require('node:fs/promises');
const http = require('node:http');
const path = require('node:path');
const { ConsoleStore, SCOPES } = require('./vi-store');
const { ConfigValidationError, LauncherConfigStore, MAX_CONFIG_BYTES, makeEtag, publicProjection } = require('./config-store');

const LAUNCHER_ROOT = path.resolve(__dirname, '..');
const PUBLIC_DIR = path.join(__dirname, 'public');
const SESSION_COOKIE = 'launcher_vi_session';
const SESSION_TTL_MS = 8 * 60 * 60 * 1000;
const SESSION_LIMIT = 64;
const LOGIN_WINDOW_MS = 15 * 60 * 1000;
const LOGIN_FAILURE_LIMIT = 8;
const MAX_LOGIN_BYTES = 4096;
// Four translations of 4000 UTF-16 code units plus JSON encoding and metadata.
const MAX_NOTE_BYTES = 128 * 1024;
const LOOPBACK_NAMES = ['localhost', '127.0.0.1', '[::1]'];
const MIME_TYPES = new Map([
  ['.html', 'text/html; charset=utf-8'],
  ['.css', 'text/css; charset=utf-8'],
  ['.js', 'text/javascript; charset=utf-8'],
  ['.svg', 'image/svg+xml'],
  ['.json', 'application/json; charset=utf-8'],
]);

class HttpError extends Error {
  constructor(status, code, message, headers = {}) {
    super(message);
    this.status = status;
    this.code = code;
    this.headers = headers;
  }
}

function normalizeOrigin(value) {
  if (!value) return '';
  let url;
  try {
    url = new URL(value);
  } catch {
    throw new Error('LAUNCHER_PUBLIC_ORIGIN must be an absolute origin.');
  }
  if (!['http:', 'https:'].includes(url.protocol) || url.username || url.password
    || url.pathname !== '/' || url.search || url.hash || url.origin !== value.replace(/\/$/u, '')) {
    throw new Error('LAUNCHER_PUBLIC_ORIGIN must contain only a scheme, host, and optional port.');
  }
  return url.origin;
}

function digestKey(key) {
  return crypto.createHash('sha256').update(key, 'utf8').digest();
}

function validateTransport(host, publicOrigin, secure) {
  if (host !== '127.0.0.1' && host !== '::1') {
    throw new Error('LAUNCHER_HOST must be 127.0.0.1 or ::1. Use a local HTTPS reverse proxy for public access.');
  }
  if (publicOrigin.startsWith('http://') && !LOOPBACK_NAMES.includes(new URL(publicOrigin).hostname)) {
    throw new Error('LAUNCHER_PUBLIC_ORIGIN must use HTTPS except for local loopback development.');
  }
  if (publicOrigin.startsWith('https://') !== secure) {
    throw new Error('HTTPS LAUNCHER_PUBLIC_ORIGIN requires a secure cookie; plain local HTTP requires it off.');
  }
}

function cookieValue(request, name) {
  const header = request.headers.cookie || '';
  for (const segment of header.split(';')) {
    const separator = segment.indexOf('=');
    if (separator < 0) continue;
    if (segment.slice(0, separator).trim() === name) return segment.slice(separator + 1).trim();
  }
  return '';
}

function allowedRequestOrigin(request, expectedOrigin) {
  const authority = request.headers.host?.toLowerCase();
  if (expectedOrigin && new URL(expectedOrigin).host !== authority) return '';
  if (expectedOrigin.startsWith('https://')) return expectedOrigin;

  const port = request.socket.localPort;
  const suffix = port === 80 ? '' : `:${port}`;
  return LOOPBACK_NAMES.some(name => authority === name + suffix) ? `http://${authority}` : '';
}

function originIsAllowed(request, expectedOrigin) {
  const allowedOrigin = allowedRequestOrigin(request, expectedOrigin);
  return Boolean(allowedOrigin && request.headers.origin === allowedOrigin);
}

function createRuntimeOptions(env = process.env) {
  const portValue = env.LAUNCHER_PORT || '8788';
  const port = Number(portValue);
  if (!Number.isInteger(port) || port < 1 || port > 65535) throw new Error('LAUNCHER_PORT must be an integer from 1 to 65535.');

  const host = env.LAUNCHER_HOST || '127.0.0.1';
  const adminKey = env.LAUNCHER_ADMIN_KEY || '';
  const publicOrigin = normalizeOrigin(env.LAUNCHER_PUBLIC_ORIGIN || '');
  const secureSetting = (env.LAUNCHER_COOKIE_SECURE || '').toLowerCase();
  if (secureSetting && !['1', 'true', 'yes', '0', 'false', 'no'].includes(secureSetting)) {
    throw new Error('LAUNCHER_COOKIE_SECURE must be true or false.');
  }
  const cookieSecure = secureSetting ? ['1', 'true', 'yes'].includes(secureSetting) : publicOrigin.startsWith('https://');
  validateTransport(host, publicOrigin, cookieSecure);

  const resolveProjectPath = value => path.isAbsolute(value) ? value : path.resolve(LAUNCHER_ROOT, value);
  const dataDir = env.LAUNCHER_DATA_DIR
    ? resolveProjectPath(env.LAUNCHER_DATA_DIR)
    : path.join(__dirname, 'data');
  const defaultsFile = env.LAUNCHER_DEFAULTS_FILE
    ? resolveProjectPath(env.LAUNCHER_DEFAULTS_FILE)
    : path.join(LAUNCHER_ROOT, 'launcher-defaults.json');

  return { host, port, adminKey, cookieSecure, publicOrigin, dataDir, defaultsFile };
}

function securityHeaders(response) {
  response.setHeader('X-Content-Type-Options', 'nosniff');
  response.setHeader('X-Frame-Options', 'DENY');
  response.setHeader('Referrer-Policy', 'no-referrer');
  response.setHeader('Permissions-Policy', 'camera=(), microphone=(), geolocation=()');
  response.setHeader('Cross-Origin-Resource-Policy', 'same-origin');
  response.setHeader(
    'Content-Security-Policy',
    "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' https:; connect-src 'self'; object-src 'none'; base-uri 'none'; frame-ancestors 'none'; form-action 'self'",
  );
}

function sendJson(response, request, status, value, headers = {}) {
  const body = Buffer.from(JSON.stringify(value), 'utf8');
  response.writeHead(status, {
    'Content-Type': 'application/json; charset=utf-8',
    'Content-Length': body.length,
    'Cache-Control': 'no-store',
    ...headers,
  });
  response.end(request.method === 'HEAD' ? undefined : body);
}

function sendNotModified(response, etag, cacheControl) {
  response.writeHead(304, { ETag: etag, 'Cache-Control': cacheControl });
  response.end();
}

function matchesReadValidator(header, etag) {
  return header === '*' || Boolean(header?.split(',').some(tag => tag.trim().replace(/^W\//u, '') === etag));
}

async function readJsonBody(request, maxBytes) {
  const contentType = request.headers['content-type'] || '';
  if (!/^application\/json(?:\s*;|$)/iu.test(contentType)) {
    throw new HttpError(415, 'json_required', '请求必须使用 application/json。');
  }
  const tooLarge = () => new HttpError(413, 'body_too_large', '请求内容过大。', { Connection: 'close' });
  const declaredLength = Number(request.headers['content-length'] || 0);
  if (declaredLength > maxBytes) throw tooLarge();

  const chunks = [];
  let size = 0;
  for await (const chunk of request.iterator({ destroyOnReturn: false })) {
    size += chunk.length;
    if (size > maxBytes) throw tooLarge();
    chunks.push(chunk);
  }
  try {
    return JSON.parse(new TextDecoder('utf-8', { fatal: true }).decode(Buffer.concat(chunks, size)));
  } catch {
    throw new HttpError(400, 'invalid_json', '请求 JSON 格式无效。');
  }
}

function makeSessionCookie(sessionId, secure, maxAgeSeconds = Math.floor(SESSION_TTL_MS / 1000)) {
  const name = secure ? `__Host-${SESSION_COOKIE}` : SESSION_COOKIE;
  return `${name}=${sessionId}; Path=/; HttpOnly; SameSite=Strict; Max-Age=${maxAgeSeconds}${secure ? '; Secure' : ''}`;
}

async function serveStatic(response, request, filename) {
  const mime = MIME_TYPES.get(path.extname(filename));
  if (!mime) throw new HttpError(404, 'not_found', '未找到页面。');
  let body;
  try {
    body = await fs.readFile(path.join(PUBLIC_DIR, filename));
  } catch (error) {
    if (error.code === 'ENOENT') throw new HttpError(404, 'not_found', '未找到页面。');
    throw error;
  }
  response.writeHead(200, {
    'Content-Type': mime,
    'Content-Length': body.length,
    'Cache-Control': 'no-cache',
  });
  response.end(request.method === 'HEAD' ? undefined : body);
}

async function createLauncherServer(options = {}) {
  const host = options.host || '127.0.0.1';
  const port = options.port ?? 8788;
  const adminKey = options.adminKey || '';
  const publicOrigin = normalizeOrigin(options.publicOrigin || '');
  const cookieSecure = options.cookieSecure ?? publicOrigin.startsWith('https://');
  validateTransport(host, publicOrigin, cookieSecure);
  if (adminKey && (Buffer.byteLength(adminKey, 'utf8') < 32 || adminKey.length > 512)) {
    throw new Error('LAUNCHER_ADMIN_KEY must contain at least 32 UTF-8 bytes and at most 512 UTF-16 code units.');
  }
  const keyHash = adminKey ? digestKey(adminKey) : null;

  const store = options.store || await new LauncherConfigStore({
    dataDir: options.dataDir || path.join(__dirname, 'data'),
    defaultsFile: options.defaultsFile || path.join(LAUNCHER_ROOT, 'launcher-defaults.json'),
  }).initialize();
  if (publicOrigin.startsWith('https://') && store.source === 'built-in-empty') {
    throw new Error('HTTPS mode requires a valid defaults file or an existing persistent configuration.');
  }
  const viStore = options.viStore || await new ConsoleStore(options.dataDir || path.join(__dirname, 'data')).initialize();
  const sessions = new Map();
  // The proxy is the only network peer in production; do not read forwarded IP headers.
  let loginFailures = 0;
  let loginWindowEnds = 0;

  function getSession(request) {
    const id = cookieValue(request, cookieSecure ? `__Host-${SESSION_COOKIE}` : SESSION_COOKIE);
    const expiresAt = sessions.get(id);
    if (!expiresAt) return '';
    if (expiresAt <= Date.now()) {
      sessions.delete(id);
      return '';
    }
    return id;
  }

  function checkLoginLimit(now) {
    if (now >= loginWindowEnds) loginFailures = 0;
    if (loginFailures >= LOGIN_FAILURE_LIMIT) {
      const retryAfter = Math.max(1, Math.ceil((loginWindowEnds - now) / 1000));
      throw new HttpError(429, 'login_limited', '尝试次数过多，请稍后再试。', { 'Retry-After': String(retryAfter) });
    }
  }

  async function handle(request, response) {
    securityHeaders(response);
    if (!request.url?.startsWith('/') || request.url.startsWith('//') || request.url.includes('\\')) {
      throw new HttpError(400, 'invalid_request_target', '请求路径无效。');
    }
    const parsed = new URL(request.url, 'http://launcher.invalid');
    const pathname = parsed.pathname;
    if (!allowedRequestOrigin(request, publicOrigin)) {
      throw new HttpError(421, 'host_rejected', '不接受此域名的请求。');
    }

    if (pathname === '/vi/' || pathname === '/vi') {
      try {
        const { handleViIntro } = require('./vi-intro');
        if (typeof handleViIntro === 'function') return await handleViIntro(request, response, pathname);
      } catch (error) { if (error.code !== 'MODULE_NOT_FOUND' || !String(error.message).includes('./vi-intro')) throw error; }
    }
    if (pathname === '/vi/vi-intro.css' || pathname === '/vi/vi-intro.js') {
      if (!['GET', 'HEAD'].includes(request.method)) throw new HttpError(405, 'method_not_allowed', '页面资源只支持 GET 或 HEAD。', { Allow: 'GET, HEAD' });
      return serveStatic(response, request, pathname.endsWith('.css') ? 'vi-intro.css' : 'vi-intro.js');
    }
    if ((pathname === '/vi/console' || pathname === '/vi/console/' || pathname === '/vi/console/index.html') && ['GET', 'HEAD'].includes(request.method)) return serveStatic(response, request, 'vi.html');
    if (pathname === '/vi/console/vi.css' && ['GET', 'HEAD'].includes(request.method)) return serveStatic(response, request, 'vi.css');
    if (pathname === '/vi/console/vi.js' && ['GET', 'HEAD'].includes(request.method)) return serveStatic(response, request, 'vi.js');
    if (pathname === '/vi/console/api/' && ['GET', 'HEAD'].includes(request.method)) return serveStatic(response, request, 'vi-api.html');
    if (pathname === '/vi/console/openapi.json' && ['GET', 'HEAD'].includes(request.method)) return serveStatic(response, request, 'vi-openapi.json');

    if (pathname === '/api/launcher/notes' && ['GET','HEAD'].includes(request.method)) {
      const notes = { version: 1, notes: viStore.publicNotes() };
      const etag = makeEtag(notes);
      if (matchesReadValidator(request.headers['if-none-match'], etag)) return sendNotModified(response, etag, 'no-cache, must-revalidate');
      return sendJson(response, request, 200, notes, { ETag: etag, 'Cache-Control':'no-cache, must-revalidate' });
    }
    if (pathname === '/api/launcher/notes') throw new HttpError(405, 'method_not_allowed', '公开接口只读。', { Allow: 'GET, HEAD' });

    if (pathname.startsWith('/api/launcher/agent/v1/') || pathname.startsWith('/api/launcher/admin/vi/')) {
      const isAgent = pathname.startsWith('/api/launcher/agent/v1/');
      const base = isAgent ? '/api/launcher/agent/v1/' : '/api/launcher/admin/vi/';
      const action = pathname.slice(base.length);
      const authorization = request.headers.authorization;
      const principal = isAgent ? (typeof authorization === 'string' && authorization.startsWith('Bearer ') && !request.headers.cookie ? viStore.authenticate(authorization.slice(7)) : null) : (!authorization && adminKey && getSession(request) ? { id: 'owner', scopes: SCOPES } : null);
      if (!principal) throw new HttpError(401, 'authentication_required', '未获授权。');
      const needs = { repositories: request.method === 'GET' ? 'repositories:read' : 'repositories:write', updates:'updates:read', notes: request.method === 'GET' ? 'notes:read' : 'notes:draft' };
      const resource = action.split('/')[0];
      if (!['repositories','updates','notes','credentials'].includes(resource)) throw new HttpError(404,'not_found','未找到接口。');
      if (isAgent && resource === 'credentials') throw new HttpError(403,'scope_denied','此操作仅限站长。');
      if (resource !== 'credentials' && !principal.scopes.includes(needs[resource])) throw new HttpError(403,'scope_denied','权限不足。');
      if (request.method !== 'GET' && (!isAgent && !originIsAllowed(request,publicOrigin) || isAgent && request.headers.origin)) throw new HttpError(403,'origin_rejected','请求来源未获允许。');
      const etagRequired = () => { const match = request.headers['if-match']; if (typeof match !== 'string' || !match) throw new HttpError(428,'if_match_required','必须提供 If-Match。'); return match; };
      const fail = error => { if (error.code === 'etag_mismatch') throw new HttpError(412,'version_conflict','请重新读取最新版本。'); if (error.message === 'duplicate_id') throw new HttpError(409,'duplicate_id','ID 已使用。'); if (error.message === 'not_found') throw new HttpError(404,'not_found','未找到条目。'); if (error.message === 'published_immutable') throw new HttpError(409,'published_immutable','已发布日志不可更改。'); if (error.message === 'invalid_credential' || error.message === 'invalid_note' || error.message === 'note_fields' || error.message === 'notes_limit') throw new HttpError(400,'invalid_input','输入格式无效。'); throw error; };
      if (action === 'repositories') {
        if (request.method === 'GET') return sendJson(response,request,200,{ repositories:store.snapshot().repositories },{ ETag:store.etag });
        if (request.method === 'PUT') {
          const match = etagRequired(); const input = await readJsonBody(request,MAX_CONFIG_BYTES);
          if (!input || Object.keys(input).join(',') !== 'repositories' || !Array.isArray(input.repositories)) throw new HttpError(400,'invalid_input','只允许 repositories 字段。');
          try { const result = await store.save({ ...store.snapshot(), repositories:input.repositories },match,
              () => viStore.recordIntent(principal.id, 'repositories:write'));
            return sendJson(response,request,200,{ repositories: result.config.repositories },{ ETag:result.etag }); }
          catch(error) { if (error instanceof ConfigValidationError) return sendJson(response,request,400,{error:'invalid_config',issues:error.issues}); fail(error); }
        }
      }
      if (action === 'updates' && request.method === 'GET') {
        return sendJson(response,request,200,{ status:'external-signed-publisher', publishEnabled:false, channels:['stable'], nodes:['hong-kong','mainland'],
          reason:'No online candidate, draft schedule, upload, signing or activation endpoint. Use updates/publish.js and updates/deploy.ps1 with independent preflight and explicit human approval.' });
      }
      if (action === 'notes' && request.method === 'GET') return sendJson(response,request,200,{version:1,notes:viStore.snapshotNotes()},{ ETag:viStore.etagNotes() });
      if (action === 'notes' && request.method === 'PUT') {
        const match=etagRequired(); const body=await readJsonBody(request,MAX_NOTE_BYTES);
        try { await viStore.draft(principal.id,body,match); return sendJson(response,request,200,{version:1,notes:viStore.snapshotNotes()},{ETag:viStore.etagNotes()}); } catch(error) { fail(error); }
      }
      if (!isAgent && action.startsWith('notes/') && action.endsWith('/publish') && request.method === 'POST') {
        const id=action.slice(6,-8); const match=etagRequired();
        try { await viStore.publish(principal.id,id,match); return sendJson(response,request,200,{version:1,notes:viStore.snapshotNotes()},{ETag:viStore.etagNotes()}); } catch(error) { fail(error); }
      }
      if (!isAgent && action === 'credentials' && request.method === 'GET') return sendJson(response,request,200,{credentials:viStore.credentials()});
      if (!isAgent && action === 'credentials' && request.method === 'POST') {
        const body=await readJsonBody(request,4096);
        try { const token=await viStore.issue(principal.id,body); return sendJson(response,request,201,{token,id:body.id},{'Cache-Control':'no-store'}); } catch(error) { fail(error); }
      }
      if (!isAgent && action.startsWith('credentials/') && request.method === 'DELETE') {
        try { await viStore.revoke(principal.id,action.slice(12)); return sendJson(response,request,200,{revoked:true}); } catch(error) { fail(error); }
      }
      throw new HttpError(405,'method_not_allowed','不支持此操作。');
    }

    if ((pathname === '/console' || pathname === '/console/' || pathname === '/console/index.html')
      && ['GET', 'HEAD'].includes(request.method)) {
      return serveStatic(response, request, 'index.html');
    }
    if (pathname === '/console/app.css' && ['GET', 'HEAD'].includes(request.method)) {
      return serveStatic(response, request, 'app.css');
    }
    if (pathname === '/console/app.js' && ['GET', 'HEAD'].includes(request.method)) {
      return serveStatic(response, request, 'app.js');
    }
    if (pathname === '/console/fluent.svg' && ['GET', 'HEAD'].includes(request.method)) {
      return serveStatic(response, request, 'fluent.svg');
    }

    if (pathname === '/api/launcher/config') {
      if (!['GET', 'HEAD'].includes(request.method)) {
        throw new HttpError(405, 'method_not_allowed', '公开接口只读。', { Allow: 'GET, HEAD' });
      }
      const config = publicProjection(store.snapshot());
      const etag = makeEtag(config);
      const cacheControl = 'no-cache, must-revalidate';
      if (matchesReadValidator(request.headers['if-none-match'], etag)) return sendNotModified(response, etag, cacheControl);
      return sendJson(response, request, 200, config, { ETag: etag, 'Cache-Control': cacheControl });
    }

    if (pathname === '/api/launcher/admin/session' && request.method === 'GET') {
      if (!adminKey) return sendJson(response, request, 200, { enabled: false, authenticated: false });
      return sendJson(response, request, 200, {
        enabled: true,
        authenticated: Boolean(getSession(request)),
      });
    }

    if (pathname === '/api/launcher/admin/session' && request.method === 'POST') {
      if (!originIsAllowed(request, publicOrigin)) throw new HttpError(403, 'origin_rejected', '请求来源未获允许。');
      if (!keyHash) throw new HttpError(503, 'management_disabled', '管理功能尚未配置管理密钥。');
      checkLoginLimit(Date.now());
      const body = await readJsonBody(request, MAX_LOGIN_BYTES);
      const now = Date.now();
      checkLoginLimit(now);
      const submittedKey = body && typeof body === 'object' && !Array.isArray(body) ? body.key : undefined;
      if (typeof submittedKey !== 'string' || !crypto.timingSafeEqual(digestKey(submittedKey), keyHash)) {
        if (loginFailures === 0) loginWindowEnds = now + LOGIN_WINDOW_MS;
        loginFailures += 1;
        checkLoginLimit(now);
        throw new HttpError(401, 'invalid_credentials', '管理密钥不正确。');
      }
      loginFailures = 0;
      sessions.delete(getSession(request));
      for (const [id, expiresAt] of sessions) if (expiresAt <= now) sessions.delete(id);
      if (sessions.size >= SESSION_LIMIT) sessions.delete(sessions.keys().next().value);
      const sessionId = crypto.randomBytes(32).toString('hex');
      sessions.set(sessionId, now + SESSION_TTL_MS);
      return sendJson(response, request, 200, { authenticated: true }, {
        'Set-Cookie': makeSessionCookie(sessionId, cookieSecure),
      });
    }

    if (pathname === '/api/launcher/admin/session' && request.method === 'DELETE') {
      if (!originIsAllowed(request, publicOrigin)) throw new HttpError(403, 'origin_rejected', '请求来源未获允许。');
      sessions.delete(getSession(request));
      return sendJson(response, request, 200, { authenticated: false }, {
        'Set-Cookie': makeSessionCookie('', cookieSecure, 0),
      });
    }

    if (pathname === '/api/launcher/admin/config') {
      if (!adminKey) throw new HttpError(503, 'management_disabled', '管理功能尚未配置管理密钥。');
      if (!getSession(request)) throw new HttpError(401, 'authentication_required', '请先登录管理控制台。');

      if (request.method === 'GET') {
        const config = store.snapshot();
        if (matchesReadValidator(request.headers['if-none-match'], store.etag)) {
          return sendNotModified(response, store.etag, 'no-store');
        }
        return sendJson(response, request, 200, config, { ETag: store.etag });
      }

      if (request.method === 'PUT') {
        if (!originIsAllowed(request, publicOrigin)) throw new HttpError(403, 'origin_rejected', '请求来源未获允许。');
        const expectedEtag = request.headers['if-match'];
        if (typeof expectedEtag !== 'string' || !expectedEtag) {
          throw new HttpError(428, 'if_match_required', '保存前必须读取最新配置版本。');
        }
        const body = await readJsonBody(request, MAX_CONFIG_BYTES);
        if (!getSession(request)) throw new HttpError(401, 'authentication_required', '请先登录管理控制台。');
        try {
          const saved = await store.save(body, expectedEtag);
          return sendJson(response, request, 200, saved.config, { ETag: saved.etag });
        } catch (error) {
          if (error.code === 'etag_mismatch') {
            throw new HttpError(412, 'version_conflict', '配置已被其他会话更新，请先重新读取。', { ETag: store.etag });
          }
          if (error instanceof ConfigValidationError) {
            return sendJson(response, request, 400, {
              error: error.code,
              message: '配置内容不符合要求。',
              issues: error.issues,
            });
          }
          throw error;
        }
      }

      throw new HttpError(405, 'method_not_allowed', '不支持此请求方法。', { Allow: 'GET, PUT' });
    }

    if (pathname.startsWith('/api/launcher/admin/')) {
      if (!adminKey) throw new HttpError(503, 'management_disabled', '管理功能尚未配置管理密钥。');
      throw new HttpError(404, 'not_found', '未找到接口。');
    }

    throw new HttpError(404, 'not_found', '未找到页面或接口。');
  }

  const server = http.createServer({ requestTimeout: 30_000, headersTimeout: 10_000 }, (request, response) => {
    handle(request, response).catch(error => {
      if (response.destroyed) return;
      if (response.headersSent) {
        response.destroy();
        return;
      }
      if (error instanceof HttpError) {
        return sendJson(response, request, error.status, {
          error: error.code,
          message: error.message,
          ...(error.code === 'if_match_required' || error.code === 'version_conflict'
            ? { currentEtag: store.etag }
            : {}),
        }, error.headers);
      }
      console.error(`Launcher request failed (${error.code || error.name || 'Error'}).`);
      return sendJson(response, request, 500, { error: 'internal_error', message: '服务暂时无法完成请求。' });
    });
  });

  server.on('clientError', (_error, socket) => {
    if (socket.writable) socket.end('HTTP/1.1 400 Bad Request\r\nConnection: close\r\n\r\n');
  });

  return { server, store, host, port };
}

async function main() {
  const options = createRuntimeOptions();
  const instance = await createLauncherServer(options);
  if (instance.store.source === 'built-in-empty') {
    console.warn('launcher-defaults.json not found; serving an empty schema-valid configuration until defaults are added.');
  }
  await new Promise((resolve, reject) => {
    instance.server.once('error', reject);
    instance.server.listen(options.port, options.host, resolve);
  });
  const origin = options.publicOrigin || `http://${options.host === '::1' ? '[::1]' : options.host}:${options.port}`;
  console.log(`Launcher VI console listening at ${origin}/console (loopback listener).`);
  if (!options.adminKey) console.log('Management is disabled until LAUNCHER_ADMIN_KEY is configured.');

  const shutdown = () => instance.server.close(() => process.exit(0));
  process.once('SIGINT', shutdown);
  process.once('SIGTERM', shutdown);
}

if (require.main === module) {
  main().catch(error => {
    console.error(`Launcher VI could not start: ${error.message}`);
    process.exitCode = 1;
  });
}

module.exports = { createLauncherServer, createRuntimeOptions, originIsAllowed, publicProjection };
