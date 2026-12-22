# Functions in an api/ folder

A site with an `api/` folder runs the functions in it the way Vercel does: `api/hello.js` answers at `/api/hello`, next
to the site's own pages, with nothing to set up. A project that moves over from Vercel keeps its API, and one written for
Vercel from the start runs here as it is.

## What runs

Gitberth looks for an `api/` folder in the app's folder on every deploy. These files in it are functions:

- **Node.js**: `.js`, `.mjs`, `.cjs`, `.ts`, `.mts` and `.cts` files (not `.d.ts`).
- **Python**: `.py` files.

A file or folder whose name starts with `_` or `.` isn't a function: keep shared code there (`api/_lib/db.ts`), and the
functions import it. Nothing under `node_modules` is a function either.

This works for:

- A **site of plain files**: an `index.html` in the app's folder or in `public/`.
- A site **built with a front-end tool**: Vite, Create React App, Vue, Angular, static SvelteKit, Astro with static
  output, and Next.js with `output: 'export'`.
- A `package.json` with **no framework** and nothing that starts a server (Vercel's "Other"): its build script runs when
  it has one, and its output folder (from `vercel.json` or the app's build settings), else `public/` when there is one,
  else the app's folder, is served as files.

A framework that runs its own server keeps working as it did: Next.js, Nuxt, SvelteKit with its Node adapter, Remix,
Astro with a server adapter, and Express, Fastify and other servers. Their API is their own routes (Next.js's
`pages/api` and `app/api`, Nuxt's `server/api`), and a separate `api/` folder next to them isn't run: move those functions
into the framework's routes. A server that starts itself (a `start` script, or a file that listens) keeps its `api/`
folder as its own code.

Go and Ruby functions don't run on Gitberth yet: the deploy log names them.

## Addresses

| File | Answers at |
|---|---|
| `api/hello.js` | `/api/hello`, and `/api/hello.js` |
| `api/index.js` | `/api` |
| `api/users/index.ts` | `/api/users` |
| `api/users/[id].ts` | `/api/users/42`, with `id` = `42` in the query |
| `api/files/[...path].js` | `/api/files/a/b/c`, with `path` = `["a", "b", "c"]` |
| `api/docs/[[...page]].js` | `/api/docs` and anything under it |

When two functions could answer, the more exact one does: a plain name before `[id]`, `[id]` before `[...path]`, and
`[...path]` before `[[...page]]`. Two files for one address (`api/hello.js` and `api/hello.ts`) keep the first; the deploy
log says which was left out.

They fit into the site's routing in Vercel's order, from its `vercel.json` (or Netlify's files, or the app's build
settings): headers and redirects apply first, then the site's files and its functions, then the rewrites. So a
single-page app's fallback (`/(.*)` to `/index.html`) never takes `/api/hello`, and a rewrite to `/api/hello` reaches the
function. An address under `/api` that no function answers goes on to the rewrites, as on Vercel.

`api/` and `package.json` aren't served as files.

## What a function gets

### Node.js

A function exports a handler in any of Vercel's forms:

```js
// api/hello.js: Vercel's Node helpers
export default function handler(req, res) {
  res.status(200).json({ hello: req.query.name ?? 'world' });
}
```

```js
// api/time.js: a Web handler for each method
export function GET(request) {
  return Response.json({ now: Date.now() });
}

export async function POST(request) {
  return Response.json(await request.json());
}
```

- **`(req, res)` handlers**, ES module or CommonJS (`module.exports = (req, res) => …`), get Vercel's helpers:
  `req.query` (the address's parts in it too), `req.cookies`, `req.body` (JSON, form fields, text, or a Buffer for
  `application/octet-stream`; other bodies, like file uploads, stay a stream for the function to read),
  `res.status()`, `res.send()`, `res.json()` and `res.redirect([status,] url)`. Plain Node `res.write()` and `res.end()`
  stream as they're written.
- **Web handlers**: named `GET`, `POST`, `PUT`, `PATCH`, `DELETE`, `HEAD` and `OPTIONS` exports, `export default { fetch(request) {…} }`,
  and edge functions (`export const config = { runtime: 'edge' }`) take a `Request` and return a `Response`, which can
  stream. A method with no export gets 405, with the ones there are in `Allow`.
- **`waitUntil`** from `@vercel/functions` works: the answer goes at once, and the work given to it still finishes.
- **TypeScript** is compiled as the image builds, each function with the files it imports (packages stay in
  `node_modules`). Type errors don't stop it, as on Vercel.
- **Dependencies** install with the app's own package manager, from its lockfile.
- Functions run on the Node version the app asks for (`engines.node`, `.nvmrc`, its build settings), else Node 24.

### Python

A module with `class handler(BaseHTTPRequestHandler)`, or a variable `app` that's a WSGI app (Flask) or an ASGI app
(FastAPI, Starlette), as Vercel's Python runtime takes them:

```python
# api/hello.py
from http.server import BaseHTTPRequestHandler

class handler(BaseHTTPRequestHandler):
    def do_GET(self):
        self.send_response(200)
        self.send_header("Content-Type", "text/plain")
        self.end_headers()
        self.wfile.write(b"Hello from Python")
```

Its packages come from `requirements.txt` (in the app's folder, else in `api/`), else from `pyproject.toml`'s
`dependencies`. Of those, only the ones that read as Python requirements are installed (PEP 508: a name with its
extras, versions, a URL after `@` or markers, like `fastapi[standard]>=0.115` or `pkg @ https://…`); anything else, such
as a pip option like `--index-url` or a value with a line break, isn't, and the deploy log says how many weren't. They
run on the Python of the site's image (Alpine's, 3.12 or newer). A package that has to be compiled needs a C compiler,
which the image doesn't have: most ship ready-built for Alpine.

### Both

- The app's variables, and [Vercel's own](environment-variables.md), are in `process.env` and `os.environ`.
- Each request says who asked, as Vercel says it: `x-forwarded-for` and `x-real-ip` (the visitor's address, from
  Cloudflare when the request came through a domain), `x-forwarded-proto` and `x-forwarded-host`, and, when Cloudflare
  adds visitor location headers, `x-vercel-ip-country`, `x-vercel-ip-city` and the rest.
- A header your `vercel.json` sets for a function's address takes the place of the function's own; with no rule for it,
  the function's own comes through.
- [Scheduled jobs](scheduled-jobs-and-restarts.md) from `vercel.json`'s `crons` call functions like any other address,
  with `Authorization: Bearer <CRON_SECRET>` when the app has a `CRON_SECRET`.

## Limits

- A request's body can be up to 4.5 MB, as on Vercel; a bigger one gets 413.
- A function has 300 seconds to answer, unless it says otherwise: `maxDuration` in `vercel.json`'s `functions`
  (`"api/report.js": { "maxDuration": 60 }`, globs like `api/**/*.ts` work), or in the function itself
  (`export const config = { maxDuration: 60 }`); the function's own wins. Up to 3,600. One that takes longer answers
  504; its code isn't stopped. Behind Cloudflare, an answer that takes more than 100 seconds is cut off by Cloudflare.
  `vercel.json`'s other `functions` settings (memory, regions) mean nothing here.
- An error in a function answers 500, and its stack goes to the app's [logs](logs.md). A function that can't load (a
  syntax error, a missing package) answers 500 with one short line, never its code; the log says why.
- All of an app's functions share one Node process, and its Python ones one Python process, in the site's container,
  started again if they stop. A function's memory (a cache, a counter) lasts between requests, until the next deploy or
  restart.
- Not yet: Go and Ruby functions, Vercel's Edge Middleware (`middleware.js`), Incremental Static Regeneration, and
  `api/` next to a framework with its own server.

## In Gitberth

- The deploy log lists the functions it found, like **3 functions: api/hello.js, api/users/[id].ts, api/py/hello.py**,
  and what it left out and why. The Dockerfile in the log folds Gitberth's own files (the functions server and the like)
  into one line each.
- The app's **Settings › Build and start** says **Functions: 3 from api/ (Node, Python)** after a deploy finds some.
- The site's container runs nginx with the functions beside it. A [custom Dockerfile](deploy-from-github.md) started
  from the one Gitberth wrote keeps them.

## Related

- [Move in from another host](move-in.md)
- [Deploy from GitHub or GitLab](deploy-from-github.md)
- [How Gitberth builds each kind of project](../reference/build-detection.md)
- [Scheduled jobs and restarts](scheduled-jobs-and-restarts.md)
