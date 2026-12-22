// A streamed answer: three pieces, a moment apart.
export function GET() {
  const encoder = new TextEncoder();
  const stream = new ReadableStream({
    async start(controller) {
      for (const word of ['one', 'two', 'three']) {
        controller.enqueue(encoder.encode(word + '\n'));
        await new Promise((resolve) => setTimeout(resolve, 300));
      }
      controller.close();
    },
  });
  return new Response(stream, { headers: { 'content-type': 'text/plain; charset=utf-8' } });
}
