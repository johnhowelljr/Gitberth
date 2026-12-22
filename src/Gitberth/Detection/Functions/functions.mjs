// Gitberth's functions server: runs a site's api/ functions the way Vercel does, beside the site's nginx in its
// container. Written into the image by Gitberth (from src/Gitberth/Detection/Functions in Gitberth's repo); plain Node,
// no packages. nginx sends it every address a function answers; functions.json, beside it, lists them in the order an
// address is matched. Python functions go on to the Python worker (python.py), which it starts and keeps running.
import http from 'node:http';
import net from 'node:net';
import path from 'node:path';
import crypto from 'node:crypto';
import querystring from 'node:querystring';
import { readFileSync } from 'node:fs';
import { spawn } from 'node:child_process';
import { once } from 'node:events';
import { Readable } from 'node:stream';
import { pathToFileURL } from 'node:url';
import { AsyncLocalStorage } from 'node:async_hooks';

const here = path.dirname(new URL(import.meta.url).pathname);
const manifest = JSON.parse(readFileSync(path.join(here, 'functions.json'), 'utf8'));
const routes = manifest.functions.map((f) => ({ ...f, regex: new RegExp(f.pattern) }));
const METHODS = ['GET', 'HEAD', 'OPTIONS', 'POST', 'PUT', 'PATCH', 'DELETE'];
const log = (...args) => console.error('gitberth:', ...args);
// A function's .js with import/export in a package without "type": "module" loads as a module, as on Vercel: Node's
// warning about it says nothing the site's owner needs to do here. Every other warning is printed as before.
process.removeAllListeners('warning');
process.on('warning', (w) => { if (w.code !== 'MODULE_TYPELESS_PACKAGE_JSON') console.error(w); });
process.env.NODE_ENV ??= 'production';
process.chdir(manifest.root);

// @vercel/functions' waitUntil finds the request's context here; the work it's given is kept until it's done.
const context = new AsyncLocalStorage();
const pending = new Set();
globalThis[Symbol.for('@vercel/request-context')] = { get: () => context.getStore() ?? {} };
function waitUntil(promise) {
  const work = Promise.resolve(promise)
    .catch((err) => log('work given to waitUntil failed:', err))
    .finally(() => pending.delete(work));
  pending.add(work);
}

class ApiError extends Error {
  constructor(statusCode, message) {
    super(message);
    this.statusCode = statusCode;
  }
}

// ---- which function, and its parts ----

function decode(text) {
  try { return decodeURIComponent(text); } catch { return text; }
}

function match(pathname) {
  for (const route of routes) {
    const m = route.regex.exec(pathname);
    if (!m) continue;
    const params = {};
    route.params.forEach((p, i) => {
      const value = m[i + 1];
      if (value === undefined) return;
      params[p.name] = p.catchAll ? value.split('/').map(decode) : decode(value);
    });
    return { route, params };
  }
  return null;
}

// ---- loading a function ----

const loaded = new Map();
function load(route) {
  if (!loaded.has(route.load)) {
    const url = pathToFileURL(path.join(manifest.root, route.load)).href;
    loaded.set(route.load, import(url).then(handlerOf, (err) => {
      log(`${route.file} couldn't load:`, err);
      throw Object.assign(new Error('load'), { loadFailed: true });
    }));
  }
  return loaded.get(route.load);
}

// What a module exports: a Node handler (req, res), a Web handler (Request -> Response: an edge function, or
// export default { fetch }), or Web handlers by method (export function GET).
function handlerOf(ns) {
  let mod = ns;
  // CommonJS compiled from TypeScript keeps its exports under default.
  if (mod.default && typeof mod.default === 'object' && mod.default.__esModule) mod = mod.default;
  const config = (mod.config && typeof mod.config === 'object' ? mod.config : null) ?? {};
  const own = typeof mod.maxDuration === 'number' ? mod.maxDuration : typeof config.maxDuration === 'number' ? config.maxDuration : null;
  const methods = {};
  for (const source of [mod.default && typeof mod.default === 'object' ? mod.default : {}, mod]) {
    for (const name of METHODS) if (typeof source[name] === 'function') methods[name] = source[name];
  }
  if (typeof mod.default === 'function') return { kind: config.runtime === 'edge' ? 'web' : 'node', fn: mod.default, maxDuration: own };
  if (mod.default && typeof mod.default.fetch === 'function') return { kind: 'web', fn: (req, ctx) => mod.default.fetch(req, ctx), maxDuration: own };
  if (Object.keys(methods).length > 0) return { kind: 'methods', methods, maxDuration: own };
  return { kind: 'none', maxDuration: own };
}

// ---- Vercel's Node helpers ----

function parseCookies(header) {
  const cookies = {};
  for (const part of (header || '').split(';')) {
    const at = part.indexOf('=');
    if (at < 0) continue;
    const name = part.slice(0, at).trim();
    let value = part.slice(at + 1).trim();
    if (value.startsWith('"') && value.endsWith('"')) value = value.slice(1, -1);
    if (name && !(name in cookies)) cookies[name] = decode(value);
  }
  return cookies;
}

function mediaType(header) {
  return (header || '').split(';')[0].trim().toLowerCase();
}

// The body types Vercel's helpers parse; the others (multipart and the like) stay a stream for the function to read.
const PARSED = new Set(['application/json', 'application/x-www-form-urlencoded', 'text/plain', 'application/octet-stream']);

function parseBody(body, type) {
  if (type === 'application/json') {
    const text = body.toString();
    if (!text) return {};
    try { return JSON.parse(text); } catch { throw new ApiError(400, 'Invalid JSON'); }
  }
  if (type === 'application/x-www-form-urlencoded') return querystring.parse(body.toString());
  if (type === 'text/plain') return body.toString();
  if (type === 'application/octet-stream') return body;
  return undefined;
}

async function readBody(req) {
  const chunks = [];
  let size = 0;
  for await (const chunk of req) {
    size += chunk.length;
    if (size > manifest.bodyLimit) throw new ApiError(413, 'Request Entity Too Large');
    chunks.push(chunk);
  }
  return Buffer.concat(chunks);
}

function etag(buffer) {
  return `W/"${buffer.length.toString(16)}-${crypto.createHash('sha1').update(buffer).digest('base64').substring(0, 27)}"`;
}

function send(req, res, body) {
  let chunk = body;
  switch (typeof chunk) {
    case 'string':
      if (!res.getHeader('content-type')) res.setHeader('content-type', 'text/html');
      break;
    case 'boolean':
    case 'number':
    case 'object':
      if (chunk === null) chunk = '';
      else if (Buffer.isBuffer(chunk)) {
        if (!res.getHeader('content-type')) res.setHeader('content-type', 'application/octet-stream');
      } else if (chunk instanceof Readable) {
        if (!res.getHeader('content-type')) res.setHeader('content-type', 'application/octet-stream');
        chunk.pipe(res);
        return res;
      } else return json(req, res, chunk);
      break;
  }
  if (typeof chunk === 'string') {
    const type = res.getHeader('content-type');
    if (typeof type === 'string' && !/;\s*charset=/i.test(type)) res.setHeader('content-type', `${type}; charset=utf-8`);
    chunk = Buffer.from(chunk, 'utf8');
  }
  if (chunk !== undefined) {
    res.setHeader('content-length', chunk.length);
    if (!res.getHeader('etag')) res.setHeader('etag', etag(chunk));
  }
  if (res.statusCode === 204 || res.statusCode === 304) {
    res.removeHeader('content-type');
    res.removeHeader('content-length');
    res.removeHeader('transfer-encoding');
    chunk = undefined;
  }
  if (req.method === 'HEAD' || chunk === undefined) res.end();
  else res.end(chunk);
  return res;
}

function json(req, res, value) {
  if (!res.getHeader('content-type')) res.setHeader('content-type', 'application/json; charset=utf-8');
  return send(req, res, JSON.stringify(value));
}

function addHelpers(req, res, query, body) {
  req.query = query;
  let cookies;
  Object.defineProperty(req, 'cookies', { get: () => (cookies ??= parseCookies(req.headers.cookie)), configurable: true, enumerable: true });
  if (body !== undefined) {
    let parsed;
    let done = false;
    Object.defineProperty(req, 'body', {
      get() {
        if (!done) { parsed = parseBody(body, mediaType(req.headers['content-type'])); done = true; }
        return parsed;
      },
      set(value) { parsed = value; done = true; },
      configurable: true,
      enumerable: true,
    });
  }
  res.status = (code) => { res.statusCode = code; return res; };
  res.send = (value) => send(req, res, value);
  res.json = (value) => json(req, res, value);
  res.redirect = (statusOrUrl, url) => {
    if (typeof statusOrUrl === 'string') { url = statusOrUrl; statusOrUrl = 307; }
    if (typeof statusOrUrl !== 'number' || typeof url !== 'string') {
      throw new Error("Invalid redirect arguments. Use a single URL, res.redirect('/destination'), or a status and a URL, res.redirect(307, '/destination').");
    }
    res.writeHead(statusOrUrl, { Location: url }).end();
    return res;
  };
}

// ---- Web handlers ----

function origin(req) {
  const proto = String(req.headers['x-forwarded-proto'] || 'http').split(',')[0].trim();
  const host = String(req.headers['x-forwarded-host'] || req.headers.host || 'localhost').split(',')[0].trim();
  return `${proto}://${host}`;
}

function toRequest(req, signal) {
  const headers = new Headers();
  for (let i = 0; i < req.rawHeaders.length; i += 2) {
    try { headers.append(req.rawHeaders[i], req.rawHeaders[i + 1]); } catch { /* a header fetch refuses */ }
  }
  const init = { method: req.method, headers, signal };
  if (req.method !== 'GET' && req.method !== 'HEAD') {
    init.body = Readable.toWeb(req);
    init.duplex = 'half';
  }
  return new Request(origin(req) + req.url, init);
}

async function sendResponse(response, req, res) {
  if (!(response instanceof Response)) throw new TypeError('The function returned no Response.');
  res.statusCode = response.status;
  if (response.statusText) res.statusMessage = response.statusText;
  const cookies = typeof response.headers.getSetCookie === 'function' ? response.headers.getSetCookie() : [];
  for (const [key, value] of response.headers) if (key !== 'set-cookie') res.setHeader(key, value);
  if (cookies.length > 0) res.setHeader('set-cookie', cookies);
  if (!response.body || req.method === 'HEAD') {
    res.end();
    return;
  }
  res.flushHeaders();
  const reader = response.body.getReader();
  try {
    for (;;) {
      const { done, value } = await reader.read();
      if (done) break;
      if (res.destroyed) { await reader.cancel(); return; }
      if (!res.write(value)) await Promise.race([once(res, 'drain'), once(res, 'close')]);
    }
  } finally {
    reader.releaseLock();
  }
  res.end();
}

// ---- answering ----

function answer(res, status, text, extra = {}) {
  if (res.headersSent) {
    res.destroy();
    return;
  }
  res.writeHead(status, { 'content-type': 'text/plain; charset=utf-8', 'cache-control': 'no-store', ...extra });
  res.end(text);
}

const FAILED = 'A server error has occurred\n\nFUNCTION_INVOCATION_FAILED\n';

async function runNode(route, params, handler, req, res) {
  const url = new URL(req.url, 'http://n');
  const query = querystring.parse(url.search.slice(1));
  Object.assign(query, params);
  let body;
  if (handler.kind === 'node' && req.headers['content-type'] !== undefined && PARSED.has(mediaType(req.headers['content-type']))) body = await readBody(req);
  if (handler.kind === 'node') {
    addHelpers(req, res, query, body);
    const result = await handler.fn(req, res);
    // A default export that answers with a Response, as a Web handler would.
    if (result instanceof Response && !res.headersSent) await sendResponse(result, req, res);
    return;
  }
  const controller = new AbortController();
  res.on('close', () => controller.abort());
  const request = toRequest(req, controller.signal);
  const ctx = { waitUntil, params };
  if (handler.kind === 'web') {
    await sendResponse(await handler.fn(request, ctx), req, res);
    return;
  }
  const allowed = Object.keys(handler.methods);
  let fn = handler.methods[req.method];
  if (!fn && req.method === 'HEAD') fn = handler.methods.GET;
  if (!fn && req.method === 'OPTIONS') {
    res.writeHead(204, { Allow: [...new Set([...allowed, 'OPTIONS'])].join(', ') }).end();
    return;
  }
  if (!fn) {
    answer(res, 405, 'Method Not Allowed\n', { Allow: allowed.join(', ') });
    return;
  }
  await sendResponse(await fn(request, ctx), req, res);
}

// ---- Python functions: the worker, started and kept running ----

let python = null;
let stopping = false;
function startPython() {
  // Python has its own libraries: Node's C++ ones (LD_LIBRARY_PATH) are Node's alone.
  const env = { ...process.env, PYTHONUNBUFFERED: '1' };
  delete env.LD_LIBRARY_PATH;
  python = spawn('python3', [path.join(here, 'python.py'), manifest.root, String(manifest.pythonPort)], { stdio: ['ignore', 'inherit', 'inherit'], env });
  python.on('exit', (code, sig) => {
    python = null;
    if (stopping) return;
    log(`the Python worker stopped (${sig ?? `exit ${code}`}); starting it again in a second`);
    setTimeout(startPython, 1000);
  });
}

function portOpen(port) {
  return new Promise((resolve) => {
    const socket = net.connect(port, '127.0.0.1');
    socket.once('connect', () => { socket.destroy(); resolve(true); });
    socket.once('error', () => resolve(false));
  });
}

async function pythonUp() {
  for (let i = 0; i < 300; i++) {
    if (await portOpen(manifest.pythonPort)) return true;
    await new Promise((r) => setTimeout(r, 100));
  }
  return false;
}

async function runPython(route, params, req, res) {
  if (!(await pythonUp())) {
    answer(res, 502, "The Python worker isn't running. The app's log says why.\n");
    return;
  }
  const url = new URL(req.url, 'http://n');
  // A part of the address goes in the query, as Vercel's route gives it ([id] -> ?id=42).
  for (const [name, value] of Object.entries(params)) url.searchParams.set(name, Array.isArray(value) ? value.join('/') : value);
  const headers = { ...req.headers, 'x-gitberth-function': route.load, connection: 'close' };
  await new Promise((resolve) => {
    const upstream = http.request({ host: '127.0.0.1', port: manifest.pythonPort, method: req.method, path: url.pathname + url.search, headers, agent: false }, (up) => {
      res.writeHead(up.statusCode ?? 502, up.statusMessage, up.rawHeaders.reduce((all, v, i, raw) => (i % 2 ? all : [...all, [raw[i], raw[i + 1]]]), []).flat());
      up.pipe(res);
      up.on('end', resolve);
      up.on('error', resolve);
    });
    upstream.on('error', (err) => {
      log(`${route.file}: the Python worker didn't answer:`, err.message);
      answer(res, 502, FAILED);
      resolve();
    });
    res.on('close', () => { upstream.destroy(); resolve(); });
    req.pipe(upstream);
  });
}

// ---- the server ----

async function handle(req, res) {
  const pathname = new URL(req.url, 'http://n').pathname;
  const found = match(pathname);
  if (!found) {
    answer(res, 404, 'Not Found\n');
    return;
  }
  const { route, params } = found;
  let handler = null;
  if (route.runtime === 'node') {
    try {
      handler = await load(route);
    } catch {
      answer(res, 500, "This function couldn't load (FUNCTION_INVOCATION_FAILED). The app's log says why.\n");
      return;
    }
  }
  const seconds = handler?.maxDuration ?? route.maxDuration ?? manifest.maxDuration;
  const timer = setTimeout(() => {
    log(`${route.file} took longer than its ${seconds} s (its maxDuration): its visitor got 504`);
    answer(res, 504, 'An error occurred with your deployment\n\nFUNCTION_INVOCATION_TIMEOUT\n');
  }, seconds * 1000);
  res.on('close', () => clearTimeout(timer));
  try {
    if (route.runtime === 'python') await runPython(route, params, req, res);
    else if (handler.kind === 'none') {
      log(`${route.file} exports no handler: export default function handler(req, res), export default { fetch }, or export function GET`);
      answer(res, 500, FAILED);
    } else await runNode(route, params, handler, req, res);
  } catch (err) {
    if (err instanceof ApiError) {
      answer(res, err.statusCode, `${err.message}\n`);
      return;
    }
    log(`${route.file} failed:`, err);
    answer(res, 500, FAILED);
  }
}

process.on('uncaughtException', (err) => log('an error no function caught:', err));
process.on('unhandledRejection', (err) => log('a promise no function caught:', err));

const server = http.createServer((req, res) => {
  context.run({ waitUntil, headers: req.headers, url: req.url }, () => {
    handle(req, res).catch((err) => {
      log('a request failed:', err);
      answer(res, 500, FAILED);
    });
  });
});
server.keepAliveTimeout = 5000;
server.requestTimeout = 0;
server.headersTimeout = 60000;

if (routes.some((r) => r.runtime === 'python')) startPython();
server.listen(manifest.port, '127.0.0.1', () => {
  log(`${routes.length === 1 ? '1 function' : `${routes.length} functions`} ready`);
  // Each Node function loads now, so a mistake shows in the log at once and the first visitor waits less.
  for (const route of routes) if (route.runtime === 'node') load(route).catch(() => {});
});

async function stop() {
  if (stopping) return;
  stopping = true;
  server.close();
  // What's running and the work given to waitUntil finish first, for up to 8 seconds.
  const deadline = new Promise((r) => setTimeout(r, 8000).unref());
  await Promise.race([Promise.allSettled([...pending, once(server, 'close')]), deadline]);
  if (python) python.kill('SIGTERM');
  process.exit(0);
}
process.on('SIGTERM', stop);
process.on('SIGINT', stop);
