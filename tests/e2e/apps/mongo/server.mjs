// Scenario 66's app: the database Gitberth gives it, through MongoDB's own driver as an app has it.
import http from "node:http";
import { MongoClient } from "mongodb";

const NAMES = ["DATABASE_URL", "MONGODB_URI", "MONGO_URL"];

async function check(url) {
  const variable = url.searchParams.get("db") || "DATABASE_URL";
  const value = process.env[variable];
  if (!value) return { error: `${variable} isn't set` };
  const client = new MongoClient(value, { serverSelectionTimeoutMS: 5000 });
  try {
    await client.connect();
    // The database the URL names, as an app's code gets it.
    const db = client.db();
    const add = url.searchParams.get("add");
    if (add) await db.collection("gbe2e_docs").insertOne({ note: add, at: new Date() });
    const docs = await db.collection("gbe2e_docs").find({}, { projection: { _id: 0, note: 1 } }).sort({ _id: 1 }).toArray();
    const listed = await db.admin().command({ listDatabases: 1, nameOnly: true, authorizedDatabases: true });
    let other = "written";
    try {
      await client.db("gbe2e_other").collection("x").insertOne({ x: 1 });
    } catch (e) {
      other = e && e.code === 13 ? "refused" : `error ${e && e.code}`;
    }
    return {
      variable,
      database: db.databaseName,
      docs: docs.map(d => d.note),
      databases: listed.databases.map(d => d.name).sort(),
      other,
      names: Object.fromEntries(NAMES.map(n => [n, process.env[n] === value])),
    };
  } finally {
    await client.close();
  }
}

http.createServer(async (req, res) => {
  const url = new URL(req.url, "http://localhost");
  let out;
  if (url.pathname === "/check") {
    try {
      out = await check(url);
    } catch (e) {
      out = { error: String((e && e.message) || e) };
    }
  } else out = { ok: true };
  res.writeHead(200, { "Content-Type": "application/json" });
  res.end(JSON.stringify(out));
}).listen(Number(process.env.PORT || 3000), "0.0.0.0");
