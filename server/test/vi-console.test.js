'use strict';
const assert = require('node:assert/strict');
const crypto = require('node:crypto');
const fs = require('node:fs/promises');
const path = require('node:path');
const test = require('node:test');
const { createLauncherServer } = require('../server');
const TEMP_ROOT = path.join(__dirname, '..', '.test-tmp');
async function start(t) {
  await fs.mkdir(TEMP_ROOT, { recursive: true });
  const dataDir = await fs.mkdtemp(path.join(TEMP_ROOT, 'vi-'));
  const adminKey = crypto.randomBytes(32).toString('base64url');
  const service = await createLauncherServer({ host: '127.0.0.1', port: 0, adminKey, dataDir, defaultsFile: path.join(__dirname, 'fixtures', 'launcher-defaults.json') });
  await new Promise((resolve, reject) => { service.server.once('error', reject); service.server.listen(0, '127.0.0.1', resolve); });
  const origin = `http://127.0.0.1:${service.server.address().port}`;
  t.after(async () => {
    await new Promise(resolve => { service.server.close(resolve); service.server.closeAllConnections?.(); });
    const base = await fs.realpath(TEMP_ROOT); const resolved = await fs.realpath(dataDir);
    assert.equal(path.dirname(resolved), base, 'cleanup stays within server/.test-tmp');
    await fs.rm(resolved, { recursive: true, force: true });
  });
  return { origin, adminKey, dataDir, async request(route, options = {}) {
    const headers = { ...(options.body ? { 'Content-Type': 'application/json' } : {}), ...(options.origin === false ? {} : { Origin: origin }), ...options.headers };
    return fetch(origin + route, { ...options, headers });
  } };
}
async function login(s) {
  const response = await s.request('/api/launcher/admin/session', { method: 'POST', body: JSON.stringify({ key: s.adminKey }) });
  assert.equal(response.status, 200);
  return response.headers.get('set-cookie').split(';', 1)[0];
}
test('unavailable audit destination keeps a draft unpublished and retryable', async t => {
  const s = await start(t);
  const owner = { Cookie: await login(s) };
  const notes = '/api/launcher/admin/vi/notes';
  const initial = await s.request(notes, { headers: owner });
  const saved = await s.request(notes, {
    method: 'PUT', headers: { ...owner, 'If-Match': initial.headers.get('etag') },
    body: JSON.stringify({ id: 'draft', version: '0.2.0', text: { 'zh-CN': '一', 'zh-Hant': '一', en: 'One', ja: '一' } }),
  });
  assert.equal(saved.status, 200);
  const audit = path.join(s.dataDir, 'vi-audit.jsonl');
  await fs.rename(audit, audit + '.saved');
  await fs.mkdir(audit);
  const publish = () => s.request(notes + '/draft/publish', { method: 'POST',
    headers: { ...owner, 'If-Match': saved.headers.get('etag') } });
  assert.equal((await publish()).status, 500);
  assert.deepEqual((await (await s.request('/api/launcher/notes')).json()).notes, []);
  assert.equal(JSON.parse(await fs.readFile(path.join(s.dataDir, 'vi-console.json'), 'utf8')).notes[0].status, 'draft');
  await fs.rmdir(audit);
  await fs.rename(audit + '.saved', audit);
  assert.equal((await publish()).status, 200);
});

test('release note editor values survive saving and publishing', async t => {
  const s = await start(t);
  const owner = { Cookie: await login(s) };
  const route = '/api/launcher/admin/vi/notes';
  for (const [id, value] of [
    ['paragraphs', '第一段\n\n第二段'],
    ['full-length', '界'.repeat(4000)],
  ]) {
    await t.test(id, async () => {
      const initial = await s.request(route, { headers: owner });
      const text = Object.fromEntries(['zh-CN', 'zh-Hant', 'en', 'ja'].map(lang => [lang, value]));
      const saved = await s.request(route, {
        method: 'PUT', headers: { ...owner, 'If-Match': initial.headers.get('etag') },
        body: JSON.stringify({ id, version: '0.1.2-alpha.4', text }),
      });
      assert.equal(saved.status, 200);
      const published = await s.request(`${route}/${id}/publish`, {
        method: 'POST', headers: { ...owner, 'If-Match': saved.headers.get('etag') },
      });
      assert.equal(published.status, 200);
      const feed = await (await s.request('/api/launcher/notes')).json();
      assert.deepEqual(feed.notes.find(note => note.id === id).text, text);
    });
  }
});

test('stale release note edits and publishes return a conflict', async t => {
  const s = await start(t);
  const owner = { Cookie: await login(s) };
  const route = '/api/launcher/admin/vi/notes';
  const initial = await s.request(route, { headers: owner });
  const headers = { ...owner, 'If-Match': initial.headers.get('etag') };
  const body = JSON.stringify({ id: 'release', version: '0.1.2', text: { 'zh-CN': '甲', 'zh-Hant': '乙', en: 'A', ja: 'あ' } });
  assert.equal((await s.request(route, { method: 'PUT', headers, body })).status, 200);
  for (const [url, options] of [
    [route, { method: 'PUT', headers, body }],
    [route + '/release/publish', { method: 'POST', headers }],
  ]) {
    const response = await s.request(url, options);
    assert.equal(response.status, 412);
    assert.equal((await response.json()).error, 'version_conflict');
  }
  assert.deepEqual((await (await s.request('/api/launcher/notes')).json()).notes, []);
});
test('console routes and intro injection point preserve public /vi/ ownership', async t => {
  const s = await start(t);
  for (const [route, expectedType] of [['/vi/console/', 'text/html'], ['/vi/console/vi.js', 'text/javascript'], ['/vi/console/api/', 'text/html'], ['/vi/console/openapi.json', 'application/json']]) {
    const response = await s.request(route, { origin: false }); assert.equal(response.status, 200, route); assert.match(response.headers.get('content-type'), new RegExp(expectedType));
  }
  assert.equal((await s.request('/console/')).status, 200, 'legacy console remains');
  const intro=await s.request('/vi/',{origin:false}); assert.equal(intro.status,200); const html=await intro.text();
  assert.match(html,/游戏，从社区/); assert.match(html,/href="\/vi\/console\/"/); assert.doesNotMatch(html,/<a[^>]+download\b|ramirinkovi:\/\//iu);
  assert.equal((await s.request('/vi/vi-intro.css',{origin:false})).status,200);
  assert.equal((await s.request('/vi/vi-intro.js',{origin:false})).status,200);
  assert.equal((await s.request('/vi/vi-intro.css',{method:'POST'})).status,405);
});
test('scoped credentials isolate sessions, notes drafts round-trip and owner publishes read-only feed', async t => {
  const s = await start(t); const cookie = await login(s); const owner = { Cookie: cookie };
  const tokenResponse = await s.request('/api/launcher/admin/vi/credentials', { method: 'POST', headers: owner, body: JSON.stringify({ id: 'ci-agent', scopes: ['notes:draft', 'notes:read'], expiresAt: new Date(Date.now() + 86400000).toISOString() }) });
  assert.equal(tokenResponse.status, 201); const { token } = await tokenResponse.json(); assert.match(token, /^lvi_[a-f0-9]{64}$/u);
  const agent = (route, options = {}) => s.request('/api/launcher/agent/v1/' + route, { ...options, origin: false, headers: { Authorization: `Bearer ${token}`, ...options.headers } });
  assert.equal((await agent('notes', { headers: { Cookie: cookie } })).status, 401, 'machine auth refuses browser cookies');
  const initial = await agent('notes'); assert.equal(initial.status, 200); let etag = initial.headers.get('etag');
  const note = { id: 'release-1', version: '0.1.0-alpha.1', text: { 'zh-CN': '修复', 'zh-Hant': '修復', en: 'Fixes', ja: '修正' } };
  const draft = await agent('notes', { method: 'PUT', headers: { 'If-Match': etag }, body: JSON.stringify(note) }); assert.equal(draft.status, 200); etag = draft.headers.get('etag'); assert.equal((await draft.json()).notes[0].status, 'draft');
  assert.equal((await agent('notes/release-1/publish', { method: 'POST', headers: { 'If-Match': etag } })).status, 405, 'agent cannot publish');
  assert.deepEqual((await (await s.request('/api/launcher/notes', { origin: false })).json()).notes, []);
  const publish = await s.request('/api/launcher/admin/vi/notes/release-1/publish', { method: 'POST', headers: { ...owner, 'If-Match': etag } }); assert.equal(publish.status, 200);
  const feed = await s.request('/api/launcher/notes', { origin: false }); const payload = await feed.json(); assert.equal(feed.status, 200); assert.deepEqual(Object.keys(payload.notes[0]).sort(), ['id', 'publishedAt', 'text', 'version']); assert.deepEqual(Object.keys(payload.notes[0].text).sort(), ['en', 'ja', 'zh-CN', 'zh-Hant']);
  const revoked = await s.request('/api/launcher/admin/vi/credentials/ci-agent', { method: 'DELETE', headers: owner }); assert.equal(revoked.status, 200); assert.equal((await agent('notes')).status, 401);
});
