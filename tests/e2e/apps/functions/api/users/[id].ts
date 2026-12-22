// TypeScript, compiled by esbuild as the image builds; its helper in api/_lib is bundled in (a helper isn't a function).
import { greet } from '../_lib/greet';

type Req = { query: Record<string, string | string[]> };
type Res = { json: (value: unknown) => void };

export default function handler(req: Req, res: Res): void {
  const id = String(req.query.id);
  res.json({ id, greeting: greet(id), typescript: true });
}
