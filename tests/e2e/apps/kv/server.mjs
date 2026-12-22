// Scenario 62's app: what Vercel KV and Upstash code does, unchanged. GET /check runs each way and answers what it gave, as
// JSON; anything else answers "kv app".
import http from "node:http";
import { Redis } from "@upstash/redis";
import { createClient, kv } from "@vercel/kv";

async function failure(call) {
  try {
    await call();
    return "allowed";
  } catch (e) {
    return String(e?.message ?? e);
  }
}

async function check() {
  const out = {};
  // Upstash's own way: Redis.fromEnv() reads UPSTASH_REDIS_REST_URL and UPSTASH_REDIS_REST_TOKEN.
  const redis = Redis.fromEnv();
  out.set = await redis.set("gbe2e:greeting", { hello: "wörld", n: 1 });
  out.get = await redis.get("gbe2e:greeting");
  out.ping = await redis.ping();
  out.incr = await redis.incr("gbe2e:counter");
  const p = redis.pipeline();
  p.set("gbe2e:a", "1");
  p.incr("gbe2e:a");
  p.get("gbe2e:a");
  out.pipeline = await p.exec();
  const m = redis.multi();
  m.set("gbe2e:b", "x");
  m.get("gbe2e:b");
  out.multi = await m.exec();
  out.nothing = await redis.get("gbe2e:nothing");
  // Older clients asked for base64 answers by default.
  const b64 = new Redis({ url: process.env.UPSTASH_REDIS_REST_URL, token: process.env.UPSTASH_REDIS_REST_TOKEN, responseEncoding: "base64" });
  out.base64 = await b64.get("gbe2e:greeting");
  out.base64Ping = await b64.ping();
  // Vercel KV: the kv object reads KV_REST_API_URL and KV_REST_API_TOKEN, and pipelines on its own.
  await kv.set("gbe2e:kv", "from vercel kv");
  out.kv = await Promise.all([kv.get("gbe2e:kv"), kv.incr("gbe2e:counter"), kv.exists("gbe2e:kv")]);
  out.hset = await kv.hset("gbe2e:h", { a: 1, b: "two" });
  out.hgetall = await kv.hgetall("gbe2e:h");
  out.keys = [];
  for await (const key of kv.scanIterator({ match: "gbe2e:*" })) out.keys.push(key);
  out.keys.sort();
  // The read-only token reads, and doesn't write.
  const ro = createClient({ url: process.env.KV_REST_API_URL, token: process.env.KV_REST_API_READ_ONLY_TOKEN, enableAutoPipelining: false });
  out.roGet = await ro.get("gbe2e:kv");
  out.roSet = await failure(() => ro.set("gbe2e:kv", "nope"));
  out.afterRo = await kv.get("gbe2e:kv");
  // A token Gitberth didn't make reaches nothing.
  out.wrong = await failure(() => new Redis({ url: process.env.KV_REST_API_URL, token: "gbkv_wrong", retry: false }).get("gbe2e:kv"));
  out.env = {
    url: process.env.KV_REST_API_URL,
    upstashUrl: process.env.UPSTASH_REDIS_REST_URL,
    tokens: [process.env.KV_REST_API_TOKEN, process.env.UPSTASH_REDIS_REST_TOKEN, process.env.KV_REST_API_READ_ONLY_TOKEN].map((t) => (t ?? "").slice(0, 5)),
    sameToken: process.env.KV_REST_API_TOKEN === process.env.UPSTASH_REDIS_REST_TOKEN,
    kvUrlIsRedisUrl: !!process.env.KV_URL && process.env.KV_URL === process.env.REDIS_URL,
  };
  return out;
}

http.createServer(async (req, res) => {
  if (req.url === "/check") {
    try {
      const body = JSON.stringify(await check());
      res.writeHead(200, { "content-type": "application/json" });
      res.end(body);
    } catch (e) {
      res.writeHead(500, { "content-type": "application/json" });
      res.end(JSON.stringify({ error: String(e?.stack ?? e) }));
    }
    return;
  }
  res.writeHead(200, { "content-type": "text/plain" });
  res.end("kv app\n");
}).listen(Number(process.env.PORT || 3000));
