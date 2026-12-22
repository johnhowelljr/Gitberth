// The vercel.json cron calls it every minute; ?peek=1 says how often it was called, and how.
const calls = (globalThis.cronCalls ??= []);

export default function handler(req, res) {
  if (req.query.peek) {
    res.json({ calls });
    return;
  }
  calls.push({ agent: req.headers['user-agent'] ?? null, at: Date.now() });
  res.send('ok');
}
