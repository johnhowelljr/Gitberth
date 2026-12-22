// Scenario 65's app: the database Gitberth gives it, through mysql2 as an app has it.
import http from "node:http";
import mysql from "mysql2/promise";

const PARTS = ["MYSQL_URL", "MYSQL_HOST", "MYSQL_PORT", "MYSQL_USER", "MYSQL_PASSWORD", "MYSQL_DATABASE"];

async function check(url) {
  const variable = url.searchParams.get("db") || "DATABASE_URL";
  const value = process.env[variable];
  if (!value) return { error: `${variable} isn't set` };
  const db = await mysql.createConnection(value);
  try {
    await db.query("CREATE TABLE IF NOT EXISTS gbe2e_rows (id INT AUTO_INCREMENT PRIMARY KEY, note VARCHAR(100) NOT NULL)");
    const add = url.searchParams.get("add");
    if (add) await db.query("INSERT INTO gbe2e_rows (note) VALUES (?)", [add]);
    const [rows] = await db.query("SELECT note FROM gbe2e_rows ORDER BY id");
    const [[version]] = await db.query("SELECT VERSION() AS v");
    const [databases] = await db.query("SHOW DATABASES");
    let view = null;
    try {
      const [v] = await db.query("SELECT n FROM gbe2e_count");
      view = v[0]?.n ?? null;
    } catch {
      view = null;
    }
    return {
      variable,
      rows: rows.map(r => r.note),
      version: version.v,
      databases: databases.map(d => Object.values(d)[0]).sort(),
      view,
      parts: Object.fromEntries(PARTS.map(p => [p, Boolean(process.env[p])])),
      partsMatch: process.env.MYSQL_URL === process.env.DATABASE_URL,
    };
  } finally {
    await db.end();
  }
}

http.createServer(async (req, res) => {
  const url = new URL(req.url, "http://localhost");
  let out;
  if (url.pathname === "/check") {
    try {
      out = await check(url);
    } catch (e) {
      out = { error: String(e && e.message || e) };
    }
  } else out = { ok: true };
  res.writeHead(200, { "Content-Type": "application/json" });
  res.end(JSON.stringify(out));
}).listen(Number(process.env.PORT || 3000), "0.0.0.0");
