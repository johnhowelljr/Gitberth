// An edge function: a Web handler, Request in and Response out, run in Node.
export const config = { runtime: 'edge' };

export default async function handler(request) {
  const url = new URL(request.url);
  return new Response(JSON.stringify({ edge: true, path: url.pathname, q: url.searchParams.get('q') }), {
    headers: { 'content-type': 'application/json', 'set-cookie': 'seen=1; Path=/' },
  });
}
