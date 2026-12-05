'use strict';
const crypto = require('node:crypto');
const fs = require('node:fs/promises');
const path = require('node:path');
const { makeEtag } = require('./config-store');
const SCOPES = ['repositories:read', 'repositories:write', 'updates:read', 'notes:read', 'notes:draft'];
const ID = /^[a-z0-9][a-z0-9-]{0,63}$/;
const LANGS = ['zh-CN', 'zh-Hant', 'en', 'ja'];
const MAX_NOTES = 100;
const clone = value => JSON.parse(JSON.stringify(value));
function requireNotesEtag(notes, expected) {
  if (expected === makeEtag(notes)) return;
  const error = new Error('The release notes changed since they were read.');
  error.code = 'etag_mismatch';
  throw error;
}
function validNote(input) {
  if (!input || typeof input !== 'object' || Array.isArray(input)
    || Object.keys(input).sort().join(',') !== 'id,text,version') throw new Error('note_fields');
  if (typeof input.id !== 'string' || !ID.test(input.id)
    || typeof input.version !== 'string' || !/^[0-9]+\.[0-9]+\.[0-9]+(?:-(?:alpha|rc)\.[0-9]+)?$/u.test(input.version)
    || !input.text || typeof input.text !== 'object' || Array.isArray(input.text)
    || Object.keys(input.text).sort().join(',') !== [...LANGS].sort().join(',')) throw new Error('invalid_note');
  for (const lang of LANGS) {
    const value = input.text[lang];
    if (typeof value !== 'string' || !value.trim() || value.length > 4000 || /[\u0000-\u0009\u000b-\u000c\u000e-\u001f\u007f]/u.test(value)) throw new Error('invalid_note');
  }
  return { id: input.id, version: input.version, text: Object.fromEntries(LANGS.map(lang => [lang, input.text[lang].trim()])) };
}
class ConsoleStore {
  constructor(dataDir) {
    this.file = path.join(dataDir, 'vi-console.json');
    this.audit = path.join(dataDir, 'vi-audit.jsonl');
    this.data = { version: 1, credentials: [], notes: [] };
    this.tail = Promise.resolve();
  }
  async initialize() {
    try {
      const existing = JSON.parse(await fs.readFile(this.file, 'utf8'));
      if (existing.version !== 1 || !Array.isArray(existing.credentials) || !Array.isArray(existing.notes)) throw Error('invalid_console_data');
      this.data = existing;
    } catch (error) { if (error.code !== 'ENOENT') throw error; }
    return this;
  }
  etagNotes() { return makeEtag(this.data.notes); }
  snapshotNotes() { return clone(this.data.notes); }
  publicNotes() { return this.snapshotNotes().filter(note => note.status === 'published').map(({ id, version, text, publishedAt }) => ({ id, version, text, publishedAt })); }
  authenticate(value) {
    if (typeof value !== 'string' || !/^lvi_[a-f0-9]{64}$/u.test(value)) return null;
    const hash = crypto.createHash('sha256').update(value).digest('hex');
    const record = this.data.credentials.find(item => item.hash === hash && !item.revokedAt && Date.parse(item.expiresAt) > Date.now());
    return record ? { id: record.id, scopes: record.scopes } : null;
  }
  credentials() { return this.data.credentials.map(({ id, scopes, expiresAt, createdAt, revokedAt }) => ({ id, scopes, expiresAt, createdAt, revokedAt })); }
  async recordIntent(actor, action) {
    // Write before committing. This record describes an attempted action even if
    // the subsequent atomic rename fails.
    await fs.mkdir(path.dirname(this.audit), { recursive: true, mode: 0o700 });
    await fs.appendFile(this.audit, JSON.stringify({ at: new Date().toISOString(), actor, action, phase: 'prepared' }) + '\n', { mode: 0o600 });
  }
  async mutate(actor, action, fn) {
    let release;
    const preceding = this.tail;
    this.tail = new Promise(resolve => { release = resolve; });
    await preceding;
    try {
      const next = clone(this.data);
      const result = fn(next);
      await fs.mkdir(path.dirname(this.file), { recursive: true, mode: 0o700 });
      const temp = `${this.file}.${process.pid}.${crypto.randomBytes(6).toString('hex')}.tmp`;
      try {
        await fs.writeFile(temp, JSON.stringify(next) + '\n', { flag: 'wx', mode: 0o600 });
        await this.recordIntent(actor, action);
        await fs.rename(temp, this.file);
      } catch (error) { await fs.rm(temp, { force: true }); throw error; }
      this.data = next;
      return result;
    } finally { release(); }
  }
  async issue(actor, { id, scopes, expiresAt }) {
    if (typeof id !== 'string' || !ID.test(id) || !Array.isArray(scopes) || !scopes.length
      || new Set(scopes).size !== scopes.length || !scopes.every(scope => SCOPES.includes(scope))
      || typeof expiresAt !== 'string' || !Number.isFinite(Date.parse(expiresAt))
      || Date.parse(expiresAt) <= Date.now() || Date.parse(expiresAt) > Date.now() + 90 * 86400000) throw Error('invalid_credential');
    const token = `lvi_${crypto.randomBytes(32).toString('hex')}`;
    await this.mutate(actor, `credential:issue:${id}`, data => {
      if (data.credentials.some(item => item.id === id)) throw Error('duplicate_id');
      data.credentials.push({ id, scopes, expiresAt, createdAt: new Date().toISOString(), revokedAt: null,
        hash: crypto.createHash('sha256').update(token).digest('hex') });
    });
    return token;
  }
  async revoke(actor, id) {
    return this.mutate(actor, `credential:revoke:${id}`, data => {
      const item = data.credentials.find(entry => entry.id === id);
      if (!item || item.revokedAt) throw Error('not_found');
      item.revokedAt = new Date().toISOString();
    });
  }
  async draft(actor, input, etag) {
    return this.mutate(actor, `note:draft:${input?.id || 'invalid'}`, data => {
      requireNotesEtag(data.notes, etag);
      const note = validNote(input);
      const index = data.notes.findIndex(item => item.id === note.id);
      if (index < 0 && data.notes.length >= MAX_NOTES) throw Error('notes_limit');
      if (index >= 0 && data.notes[index].status === 'published') throw Error('published_immutable');
      const next = { ...note, status: 'draft', publishedAt: null };
      if (index < 0) data.notes.push(next); else data.notes[index] = next;
    });
  }
  async publish(actor, id, etag) {
    return this.mutate(actor, `note:publish:${id}`, data => {
      requireNotesEtag(data.notes, etag);
      const note = data.notes.find(item => item.id === id && item.status === 'draft');
      if (!note) throw Error('not_found');
      note.status = 'published'; note.publishedAt = new Date().toISOString();
    });
  }
}
module.exports = { ConsoleStore, SCOPES };
