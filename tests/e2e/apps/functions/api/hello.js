// Vercel's Node helpers: req.query, req.cookies, req.body, res.status().json(), and an npm package (ms).
import ms from 'ms';

export default function handler(req, res) {
  res.setHeader('X-Own', 'hello');
  res.status(200).json({
    hello: req.query.name ?? 'world',
    cookie: req.cookies.flavor ?? null,
    method: req.method,
    body: req.method === 'POST' ? req.body : null,
    twoHours: ms('2h'),
    forwardedProto: req.headers['x-forwarded-proto'] ?? null,
    url: req.url,
  });
}
