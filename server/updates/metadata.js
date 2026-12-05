'use strict';

const crypto = require('node:crypto');
const { constants } = require('node:fs');
const fs = require('node:fs/promises');
const MAX_MANIFEST_BYTES = 262144;
const MAX_PACKAGE_BYTES = 2147483648;
const VERSION = /^(0|[1-9][0-9]{0,9})\.(0|[1-9][0-9]{0,9})\.(0|[1-9][0-9]{0,9})\.(0|[1-9][0-9]{0,9})$/;
const CHANNEL = /^[a-z0-9-]{1,24}$/;
const PACKAGE = /^LauncherVI-[0-9A-Za-z.-]{1,64}\.zip$/;
const HASH = /^[a-f0-9]{64}$/;
const decoder = new TextDecoder('utf-8', { fatal: true });

function validVersion(version) {
  if (typeof version !== 'string' || version.length > 43) return false;
  const match = VERSION.exec(version);
  return !!match && match.slice(1).every(part => Number(part) <= 2147483647);
}

function releaseVersion(value) {
  if (validVersion(value)) return value;
  const match = /^(0|[1-9][0-9]{0,9})\.(0|[1-9][0-9]{0,9})\.(0|[1-9][0-9]{0,9})-(alpha|rc)(?:\.([0-9]{1,9}))?$/.exec(value || '');
  if (!match) throw new Error('Release version must be four numeric components or an alpha/rc label.');
  const revision = Number(match[5]) || 1;
  const version = `${match[1]}.${match[2]}.${match[3]}.${revision}`;
  if (!validVersion(version)) throw new Error('Release version component is too large.');
  return version;
}

function verifyEnvelope(bytes, publicKey) {
  if (bytes.length > MAX_MANIFEST_BYTES) throw new Error('Manifest exceeds size limit.');
  const { payload, signature } = JSON.parse(decoder.decode(bytes));
  const decode = value => {
    if (typeof value !== 'string') throw new Error('Invalid manifest envelope.');
    const buffer = Buffer.from(value, 'base64');
    if (buffer.toString('base64') !== value) throw new Error('Noncanonical manifest envelope.');
    return buffer;
  };
  const body = decode(payload);
  if (publicKey.asymmetricKeyType !== 'rsa' || publicKey.asymmetricKeyDetails.modulusLength < 2048
    || !crypto.verify('sha256', body, { key: publicKey, padding: crypto.constants.RSA_PKCS1_PSS_PADDING, saltLength: 32 }, decode(signature))) {
    throw new Error('Manifest signature is invalid.');
  }
  const data = JSON.parse(decoder.decode(body));
  const published = typeof data.publishedAt === 'string' ? Date.parse(data.publishedAt) : NaN;
  const now = Date.now();
  if (data.schema !== 1 || !validVersion(data.version) || typeof data.channel !== 'string' || !CHANNEL.test(data.channel)
    || /\s/.test(data.channel) || data.packageFile !== 'LauncherVI-' + data.version + '.zip'
    || typeof data.sha256 !== 'string' || data.sha256.length !== 64 || !HASH.test(data.sha256)
    || !Number.isSafeInteger(data.sizeBytes) || data.sizeBytes < 1 || data.sizeBytes > MAX_PACKAGE_BYTES
    || !Number.isFinite(published) || new Date(published).toISOString() !== data.publishedAt
    || published > now + 600000 || published < now - 90 * 86400000) throw new Error('Manifest fields are invalid.');
  return data;
}

async function loadManifest(file, publicKey) {
  if (!(await fs.lstat(file)).isFile()) throw new Error('Expected a regular manifest file.');
  const handle = await fs.open(file, constants.O_RDONLY | (constants.O_NOFOLLOW ?? 0));
  try {
    const stat = await handle.stat();
    if (!stat.isFile() || stat.size > MAX_MANIFEST_BYTES) throw new Error('Invalid manifest file.');
    const buffer = Buffer.alloc(MAX_MANIFEST_BYTES + 1);
    let length = 0;
    while (length < buffer.length) {
      const { bytesRead } = await handle.read(buffer, length, buffer.length - length, null);
      if (!bytesRead) break;
      length += bytesRead;
    }
    const bytes = buffer.subarray(0, length);
    return { data: verifyEnvelope(bytes, publicKey), bytes };
  } finally { await handle.close(); }
}

async function hashPackage(handle, data) {
  const stat = await handle.stat();
  if (!stat.isFile() || stat.size !== data.sizeBytes) throw new Error('Package length does not match its manifest.');
  const hash = crypto.createHash('sha256');
  let total = 0;
  for await (const chunk of handle.createReadStream({ autoClose: false, start: 0, end: data.sizeBytes - 1 })) {
    total += chunk.length;
    hash.update(chunk);
  }
  if (total !== data.sizeBytes || hash.digest('hex') !== data.sha256) throw new Error('Package hash does not match its manifest.');
}

module.exports = { CHANNEL, PACKAGE, MAX_PACKAGE_BYTES, validVersion, releaseVersion, verifyEnvelope, loadManifest, hashPackage };
