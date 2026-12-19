// The moved app on Neon's own driver: answers with what it reads now through Gitberth's Neon stand-in, over HTTP
// (neon() with DATABASE_URL, the pooled name) and over a WebSocket (Pool with DATABASE_URL_UNPOOLED, the direct one), and
// with what its build read then (build.json). Nothing but its connection strings and NODE_EXTRA_CA_CERTS: no neonConfig.
import http from 'node:http';
import { readFileSync } from 'node:fs';
import { neon, Pool } from '@neondatabase/serverless';

async function way(run) {
  try {
    return await run();
  } catch (e) {
    return { error: String(e?.message ?? e) };
  }
}

function built() {
  try {
    return JSON.parse(readFileSync(new URL('./build.json', import.meta.url), 'utf8'));
  } catch (e) {
    return { error: String(e?.message ?? e) };
  }
}

http.createServer(async (req, res) => {
  const out = {
    http: await way(async () => (await neon(process.env.DATABASE_URL).query('SELECT count(*)::int AS n FROM orders'))[0].n),
    ws: await way(async () => {
      const pool = new Pool({ connectionString: process.env.DATABASE_URL_UNPOOLED });
      try {
        return (await pool.query("SELECT string_agg(name, ',' ORDER BY id) AS names FROM customers")).rows[0].names;
      } finally {
        await pool.end();
      }
    }),
    build: built(),
  };
  res.writeHead(200, { 'Content-Type': 'application/json' });
  res.end(JSON.stringify(out));
}).listen(Number(process.env.PORT || 3000), '0.0.0.0');
