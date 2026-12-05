'use strict';

const assert = require('node:assert/strict');
const crypto = require('node:crypto');
const fs = require('node:fs/promises');
const http = require('node:http');
const path = require('node:path');
const test = require('node:test');
const { createUpdateHandler } = require('../server');
const { releaseVersion, validVersion } = require('../metadata');
const { publish } = require('../publish');
const { verifyRelease } = require('../verify-release');

async function fixture(t) {
  const tempRoot = path.join(__dirname, '.test-tmp');
  await fs.mkdir(tempRoot, { recursive: true });
  const root = await fs.mkdtemp(path.join(tempRoot, 'case-'));
  t.after(() => fs.rm(root, { recursive: true, force: true }));
  const keys = crypto.generateKeyPairSync('rsa', { modulusLength: 2048 });
  const publicKey = keys.publicKey;
  const pkg = path.join(root, 'LauncherVI-1.2.3.4.zip');
  await fs.writeFile(pkg, Buffer.from('test package bytes'));
  const dataDirectory = path.join(root, 'feed');
  const publishOptions = { packagePath: pkg, outputDirectory: dataDirectory, version: '1.2.3.4', channel: 'stable', signingKey: keys.privateKey };
  await publish(publishOptions);
  const server = http.createServer(createUpdateHandler({ dataDirectory, publicKey }));
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  t.after(() => new Promise(resolve => server.close(resolve)));
  const origin = `http://127.0.0.1:${server.address().port}`;
  return { root, dataDirectory, publicKey, publishOptions, pkg, origin };
}

test('uses strict four-part versions and maps alpha and rc labels to the matching revisions', () => {
  assert.equal(releaseVersion('0.1.0-alpha.1'), '0.1.0.1');
  assert.equal(releaseVersion('0.1.0-rc.1'), '0.1.0.1');
  assert.equal(releaseVersion('0.1.2-alpha'), '0.1.2.1');
  assert.equal(releaseVersion('0.1.2-rc'), '0.1.2.1');
  assert.equal(releaseVersion('0.2.0-alpha.1'), '0.2.0.1');
  assert.equal(releaseVersion('0.2.0-alpha.2'), '0.2.0.2');
  assert.equal(releaseVersion('0.2.0.0'), '0.2.0.0');
  assert.ok(validVersion('0.1.1.0'));
  assert.ok(!validVersion('0.1.0-alpha.1'));
  assert.ok(!validVersion('0.1.01.0'));
  assert.ok(!validVersion('0.1.2.2147483648'));
  assert.throws(() => releaseVersion('0.1.2-beta.1'));
});

test('serves signed metadata and only the package named by it', async t => {
  const f = await fixture(t);
  const response = await fetch(`${f.origin}/api/launcher/updates/stable/latest`);
  assert.equal(response.status, 200);
  const head = await fetch(response.url, { method: 'HEAD' });
  assert.equal(head.headers.get('content-length'), response.headers.get('content-length'));
  const envelope = await response.json();
  const payload = JSON.parse(Buffer.from(envelope.payload, 'base64').toString('utf8'));
  assert.equal(payload.version, '1.2.3.4');
  const packageResponse = await fetch(`${f.origin}/api/launcher/updates/stable/packages/${payload.packageFile}`);
  assert.equal(packageResponse.status, 200);
  assert.deepEqual(Buffer.from(await packageResponse.arrayBuffer()), await fs.readFile(f.pkg));
  assert.equal((await fetch(`${f.origin}/api/launcher/updates/stable/packages/other.zip`)).status, 404);
  assert.equal((await fetch(f.origin + '/api/launcher/updates/stable/packages/%2e%2e%2fsecret')).status, 404);
  assert.equal((await fetch(response.url, { method: 'POST' })).status, 405);
});

test('rejects altered package bytes and a broken signature', async t => {
  const f = await fixture(t);
  const packagePath = path.join(f.dataDirectory, 'stable', 'packages', 'LauncherVI-1.2.3.4.zip');
  const artifact = f.origin + '/api/launcher/updates/stable/packages/LauncherVI-1.2.3.4.zip';
  assert.equal((await fetch(artifact, { method: 'HEAD' })).status, 200);
  await fs.writeFile(packagePath, Buffer.alloc((await fs.stat(packagePath)).size, 65));
  await assert.rejects(verifyRelease(f.dataDirectory, 'stable', f.publicKey), /hash/);
  assert.equal((await fetch(`${f.origin}/api/launcher/updates/stable/packages/LauncherVI-1.2.3.4.zip`)).status, 503);
  const latestPath = path.join(f.dataDirectory, 'stable', 'latest.json');
  const envelope = JSON.parse(await fs.readFile(latestPath, 'utf8'));
  envelope.signature = Buffer.alloc(256).toString('base64');
  await fs.writeFile(latestPath, JSON.stringify(envelope));
  assert.equal((await fetch(`${f.origin}/api/launcher/updates/stable/latest`)).status, 503);
});

test('publisher never overwrites an existing release bundle', async t => {
  const f = await fixture(t);
  const oldManifest = await fs.readFile(path.join(f.dataDirectory, 'stable', 'latest.json'));
  assert.equal((await verifyRelease(f.dataDirectory, 'stable', f.publicKey)).version, '1.2.3.4');
  await assert.rejects(publish(f.publishOptions), { code: 'EEXIST' });
  assert.deepEqual(await fs.readFile(path.join(f.dataDirectory, 'stable', 'latest.json')), oldManifest);
});
