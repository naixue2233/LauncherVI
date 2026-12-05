'use strict';

const crypto = require('node:crypto');
const fs = require('node:fs/promises');
const path = require('node:path');

const ID_PATTERN = /^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$/;
const TIME_PATTERN = /^(?:[01]\d|2[0-3]):[0-5]\d$/;
const HEX_COLOR_PATTERN = /^#[0-9a-fA-F]{6}$/;
const MAX_ITEMS = 200;
const MAX_CONFIG_BYTES = 512 * 1024;
const MAX_PUBLISHED_BYTES = 384 * 1024;

class ConfigValidationError extends Error {
  constructor(issues) {
    super('Launcher configuration is invalid.');
    this.name = 'ConfigValidationError';
    this.code = 'invalid_config';
    this.issues = issues;
  }
}

function isRecord(value) {
  return value !== null && typeof value === 'object' && !Array.isArray(value);
}

function addExactKeysIssue(value, expected, pathName, issues) {
  if (!isRecord(value)) {
    issues.push(`${pathName} 必须是对象`);
    return false;
  }
  const actual = Object.keys(value).sort();
  const wanted = [...expected].sort();
  if (actual.length !== wanted.length || actual.some((key, index) => key !== wanted[index])) {
    issues.push(`${pathName} 字段必须为：${wanted.join(', ')}`);
  }
  return true;
}

function readText(value, pathName, maxLength, issues, { required = true } = {}) {
  if (typeof value !== 'string') {
    issues.push(`${pathName} 必须是字符串`);
    return '';
  }
  const text = value.trim();
  if (required && !text) issues.push(`${pathName} 不能为空`);
  if (text.length > maxLength) issues.push(`${pathName} 不能超过 ${maxLength} 个字符`);
  if (/[\u0000-\u001f\u007f]/u.test(text)) issues.push(`${pathName} 不能包含控制字符`);
  return text;
}

function readHttpsUrl(value, pathName, issues, { optional = false } = {}) {
  const text = readText(value, pathName, 2048, issues, { required: !optional });
  if (!text) return '';
  try {
    const url = new URL(text);
    if (!/^https:\/\/[^/]/iu.test(text) || /[\s\\]/u.test(text)
      || url.protocol !== 'https:' || !url.hostname || url.username || url.password) {
      issues.push(`${pathName} 必须是无账号信息的 HTTPS 地址`);
    }
  } catch {
    issues.push(`${pathName} 不是有效的网址`);
  }
  return text;
}

function readId(value, pathName, issues) {
  const id = readText(value, pathName, 64, issues);
  if (id && (value !== id || !ID_PATTERN.test(id))) issues.push(`${pathName} 格式无效`);
  return id;
}

function publicProjection(config) {
  return {
    version: 1,
    repositories: config.repositories.filter(item => item.enabled),
    greetings: config.greetings.filter(item => item.enabled),
    background: config.background,
  };
}

function validateLauncherConfig(input) {
  const issues = [];
  if (!addExactKeysIssue(input, ['version', 'repositories', 'greetings', 'background'], 'config', issues)) {
    throw new ConfigValidationError(issues);
  }
  if (input.version !== 1) issues.push('version 必须为 1');

  const repositories = [];
  if (!Array.isArray(input.repositories)) {
    issues.push('repositories 必须是数组');
  } else if (input.repositories.length > MAX_ITEMS) {
    issues.push(`repositories 不能超过 ${MAX_ITEMS} 项`);
  } else {
    const ids = new Set();
    input.repositories.forEach((entry, index) => {
      const field = `repositories[${index}]`;
      if (!addExactKeysIssue(entry, ['id', 'name', 'url', 'enabled'], field, issues)) return;
      const id = readId(entry.id, `${field}.id`, issues);
      if (ids.has(id)) issues.push(`${field}.id 重复`);
      ids.add(id);
      const name = readText(entry.name, `${field}.name`, 80, issues);
      const url = readHttpsUrl(entry.url, `${field}.url`, issues, { optional: true });
      if (typeof entry.enabled !== 'boolean') issues.push(`${field}.enabled 必须是布尔值`);
      repositories.push({ id, name, url, enabled: entry.enabled === true });
    });
  }

  const greetings = [];
  if (!Array.isArray(input.greetings)) {
    issues.push('greetings 必须是数组');
  } else if (input.greetings.length > MAX_ITEMS) {
    issues.push(`greetings 不能超过 ${MAX_ITEMS} 项`);
  } else {
    const ids = new Set();
    input.greetings.forEach((entry, index) => {
      const field = `greetings[${index}]`;
      if (!addExactKeysIssue(entry, ['id', 'text', 'translations', 'days', 'start', 'end', 'enabled'], field, issues)) return;
      const id = readId(entry.id, `${field}.id`, issues);
      if (ids.has(id)) issues.push(`${field}.id 重复`);
      ids.add(id);
      const text = readText(entry.text, `${field}.text`, 240, issues);

      let translations = { en: '', ja: '' };
      if (addExactKeysIssue(entry.translations, ['en', 'ja'], `${field}.translations`, issues)) {
        translations = {
          en: readText(entry.translations.en, `${field}.translations.en`, 240, issues, { required: entry.enabled === true }),
          ja: readText(entry.translations.ja, `${field}.translations.ja`, 240, issues, { required: entry.enabled === true }),
        };
      }

      let days = [];
      if (!Array.isArray(entry.days)) {
        issues.push(`${field}.days 必须是数组`);
      } else if (entry.days.length > 7) {
        issues.push(`${field}.days 不能超过 7 项`);
      } else {
        const uniqueDays = new Set();
        for (const day of entry.days) {
          if (!Number.isInteger(day) || day < 0 || day > 6) issues.push(`${field}.days 只能包含 0–6 的整数`);
          else uniqueDays.add(day);
        }
        days = [...uniqueDays].sort((left, right) => left - right);
      }

      const start = typeof entry.start === 'string' ? entry.start : '';
      const end = typeof entry.end === 'string' ? entry.end : '';
      if (typeof entry.start !== 'string') issues.push(`${field}.start 必须是字符串`);
      if (typeof entry.end !== 'string') issues.push(`${field}.end 必须是字符串`);
      if (start !== '' && !TIME_PATTERN.test(start)) issues.push(`${field}.start 必须是 HH:mm 或空字符串`);
      if (end !== '' && !TIME_PATTERN.test(end)) issues.push(`${field}.end 必须是 HH:mm 或空字符串`);
      if ((start === '') !== (end === '')) issues.push(`${field}.start 与 end 必须同时填写或同时留空`);
      if (start && end && start === end) issues.push(`${field}.start 与 end 不能相同；全天请同时留空`);

      if (typeof entry.enabled !== 'boolean') issues.push(`${field}.enabled 必须是布尔值`);
      greetings.push({ id, text, translations, days, start, end, enabled: entry.enabled === true });
    });
  }

  let background = { color: '#FFF7FA', imageUrl: '' };
  if (addExactKeysIssue(input.background, ['color', 'imageUrl'], 'background', issues)) {
    const color = readText(input.background.color, 'background.color', 7, issues);
    if (!HEX_COLOR_PATTERN.test(color)) issues.push('background.color 必须是 #RRGGBB 格式');
    const imageUrl = readHttpsUrl(input.background.imageUrl, 'background.imageUrl', issues, { optional: true });
    background = { color: color.toUpperCase(), imageUrl };
  }

  const config = { version: 1, repositories, greetings, background };
  if (issues.length === 0) {
    if (Buffer.byteLength(JSON.stringify(config)) > MAX_CONFIG_BYTES) issues.push('管理配置不能超过 512 KiB');
    if (Buffer.byteLength(JSON.stringify(publicProjection(config))) > MAX_PUBLISHED_BYTES) {
      issues.push('公开配置不能超过 384 KiB，请减少上架条目或缩短网址');
    }
  }
  if (issues.length) throw new ConfigValidationError(issues);
  return config;
}

function emptyConfig() {
  return {
    version: 1,
    repositories: [],
    greetings: [],
    background: { color: '#FFF7FA', imageUrl: '' },
  };
}

function clone(value) {
  return JSON.parse(JSON.stringify(value));
}

function makeEtag(config) {
  const digest = crypto.createHash('sha256').update(JSON.stringify(config)).digest('base64url');
  return `"sha256-${digest}"`;
}

async function readJsonFile(filePath) {
  try {
    const text = await fs.readFile(filePath, 'utf8');
    return JSON.parse(text.replace(/^\uFEFF/u, ''));
  } catch (error) {
    if (error.code === 'ENOENT') return undefined;
    if (error instanceof SyntaxError) throw new Error(`Invalid JSON in ${path.basename(filePath)}.`);
    throw error;
  }
}

async function atomicWriteJson(filePath, value) {
  const directory = path.dirname(filePath);
  await fs.mkdir(directory, { recursive: true, mode: 0o700 });
  const temporaryPath = path.join(
    directory,
    `.${path.basename(filePath)}.${process.pid}.${crypto.randomBytes(8).toString('hex')}.tmp`,
  );
  const handle = await fs.open(temporaryPath, 'wx', 0o600);
  try {
    try {
      await handle.writeFile(`${JSON.stringify(value, null, 2)}\n`, 'utf8');
      await handle.sync();
    } finally {
      await handle.close();
    }
    await fs.rename(temporaryPath, filePath);
  } catch (error) {
    await fs.unlink(temporaryPath).catch(() => {});
    throw error;
  }
}

class LauncherConfigStore {
  constructor({ dataDir, defaultsFile }) {
    this.dataDir = path.resolve(dataDir);
    this.defaultsFile = defaultsFile ? path.resolve(defaultsFile) : '';
    this.dataFile = path.join(this.dataDir, 'config.json');
    const samePath = process.platform === 'win32'
      ? this.dataFile.toLowerCase() === this.defaultsFile.toLowerCase()
      : this.dataFile === this.defaultsFile;
    if (samePath) throw new Error('The defaults and persistent configuration must be separate files.');
    this.config = emptyConfig();
    this.etag = makeEtag(this.config);
    this.writeTail = Promise.resolve();
    this.source = 'built-in-empty';
  }

  async initialize() {
    const persisted = await readJsonFile(this.dataFile);
    if (persisted !== undefined) {
      this.config = validateLauncherConfig(persisted);
      this.source = 'persistent';
    } else if (this.defaultsFile) {
      const defaults = await readJsonFile(this.defaultsFile);
      if (defaults !== undefined) {
        this.config = validateLauncherConfig(defaults);
        this.source = 'defaults-file';
      }
    }
    this.etag = makeEtag(this.config);
    return this;
  }

  snapshot() {
    return clone(this.config);
  }

  async save(input, expectedEtag, beforeCommit) {
    let release;
    const previousWrite = this.writeTail;
    this.writeTail = new Promise(resolve => { release = resolve; });
    await previousWrite;
    try {
      if (expectedEtag !== this.etag) {
        const error = new Error('The configuration changed since it was read.');
        error.code = 'etag_mismatch';
        throw error;
      }
      const next = validateLauncherConfig(input);
      if (beforeCommit) await beforeCommit();
      await atomicWriteJson(this.dataFile, next);
      this.config = next;
      this.etag = makeEtag(next);
      this.source = 'persistent';
      return { config: this.snapshot(), etag: this.etag };
    } finally {
      release();
    }
  }
}

module.exports = {
  ConfigValidationError,
  LauncherConfigStore,
  MAX_CONFIG_BYTES,
  makeEtag,
  publicProjection,
  validateLauncherConfig,
};
