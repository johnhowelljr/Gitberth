// Web handlers by method: GET and POST answer, anything else gets 405 with Allow.
export function GET() {
  return Response.json({ method: 'GET' });
}

export async function POST(request) {
  const body = await request.json();
  return Response.json({ method: 'POST', got: body });
}
