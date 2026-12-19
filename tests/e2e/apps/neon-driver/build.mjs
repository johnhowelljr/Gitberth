// Runs while the moved app's image builds (npm run build), as a Next.js page that queries its database at build time
// does: reads once through Gitberth's Neon stand-in over HTTP, with nothing but DATABASE_URL and NODE_EXTRA_CA_CERTS (the
// certificate is there while it builds), and keeps the answer in build.json for server.mjs. A read that fails keeps its
// error instead, so the scenario says what went wrong; the build itself goes on.
import { writeFileSync } from 'node:fs';
import { neon } from '@neondatabase/serverless';

let out;
try {
  const [row] = await neon(process.env.DATABASE_URL).query(
    "SELECT (SELECT count(*)::int FROM orders) AS orders, (SELECT string_agg(name, ',' ORDER BY id) FROM customers) AS customers");
  out = row;
} catch (e) {
  out = { error: String(e?.message ?? e), cause: String(e?.cause?.message ?? e?.cause ?? '') || null };
}
writeFileSync(new URL('./build.json', import.meta.url), JSON.stringify(out));
console.log('build-time read:', JSON.stringify(out));
