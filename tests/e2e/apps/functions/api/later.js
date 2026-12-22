// waitUntil from @vercel/functions: the answer goes at once, and the work given to it still finishes.
import { waitUntil } from '@vercel/functions';

export default function handler(req, res) {
  if (req.query.check) {
    res.json({ done: globalThis.laterDone ?? false });
    return;
  }
  waitUntil(new Promise((resolve) => setTimeout(() => { globalThis.laterDone = true; resolve(); }, 500)));
  res.json({ queued: true });
}
