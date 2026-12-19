// Reads the table through the Neon stand-in every way an app does, with nothing but DATABASE_URL, POSTGRES_URL (pooled),
// POSTGRES_URL_NON_POOLING and NODE_EXTRA_CA_CERTS: no neonConfig, no fetchEndpoint, no wsProxy. Neon's own driver over
// HTTP (neon(): https://api.<the rest of the host>/sql) and over a WebSocket (Pool and Client: wss://<host>/v2, on Node's
// own WebSocket), its 0.10 line (both) and its 0.7 line (HTTP to https://<host>/sql), and @vercel/postgres's sql (pooled,
// over HTTP) and createClient (direct, over the ws package). Prints one JSON line: each way's rows, or its error.
import { neon, Pool, Client } from '@neondatabase/serverless';
import { neon as neon010, Pool as Pool010 } from 'neon-0-10';
import { neon as neon07 } from 'neon-0-7';
import { sql as vercelSql, createClient } from '@vercel/postgres';

const url = process.env.DATABASE_URL;
const select = 'SELECT id, name, ok, price, meta, at, note FROM items ORDER BY id';
const out = {};

async function way(name, run) {
  try {
    out[name] = await run();
  } catch (e) {
    out[name] = { error: String(e?.message ?? e), code: e?.code ?? null };
  }
}

// Dates as their ISO text, so the scenario compares plain JSON.
const plain = (rows) => rows.map((r) => Object.fromEntries(Object.entries(r).map(([k, v]) => [k, v instanceof Date ? v.toISOString() : v])));

async function pooled(PoolType, text, params) {
  const pool = new PoolType({ connectionString: url });
  try {
    return plain((await pool.query(text, params)).rows);
  } finally {
    await pool.end();
  }
}

await way('http', async () => plain(await neon(url).query(select)));
await way('http_param', async () => {
  const sql = neon(url);
  return plain(await sql`SELECT name FROM items WHERE id = ${2}`);
});
await way('http_transaction', async () => {
  const sql = neon(url);
  const [count, who] = await sql.transaction([sql`SELECT count(*)::int AS n FROM items`, sql`SELECT current_user AS who`],
    { isolationLevel: 'RepeatableRead', readOnly: true });
  return { n: count[0].n, who: who[0].who };
});
await way('http_error', async () => {
  await neon(url).query('SELECT * FROM nothing_here');
  return 'no error';
});
await way('ws', () => pooled(Pool, select));
await way('ws_param', () => pooled(Pool, 'SELECT name FROM items WHERE id = $1', [1]));
await way('ws_client', async () => {
  const client = new Client(url);
  await client.connect();
  try {
    await client.query('BEGIN');
    await client.query('INSERT INTO items (id, name, ok) VALUES (99, $1, true)', ['from a WebSocket']);
    const seen = (await client.query('SELECT name FROM items WHERE id = 99')).rows;
    await client.query('ROLLBACK');
    return seen;
  } finally {
    await client.end();
  }
});
await way('http_0_10', async () => plain(await neon010(url)(select)));
await way('ws_0_10', () => pooled(Pool010, select));
await way('http_0_7', async () => plain(await neon07(url)(select)));
await way('vercel_sql', async () => plain((await vercelSql`SELECT id, name, ok, price, meta, at, note FROM items ORDER BY id`).rows));
await way('vercel_client', async () => {
  const client = createClient();
  await client.connect();
  try {
    return plain((await client.sql`SELECT id, name FROM items ORDER BY id`).rows);
  } finally {
    await client.end();
  }
});
const wrong = new URL(url);
wrong.password = 'not-the-password';
await way('http_wrong_password', async () => {
  await neon(wrong.toString()).query('SELECT 1');
  return 'signed in';
});
await way('ws_wrong_password', async () => {
  const pool = new Pool({ connectionString: wrong.toString() });
  try {
    await pool.query('SELECT 1');
    return 'signed in';
  } finally {
    await pool.end();
  }
});

console.log(JSON.stringify(out));
