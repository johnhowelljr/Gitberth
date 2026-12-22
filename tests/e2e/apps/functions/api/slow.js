// Takes longer than its maxDuration (2 s in vercel.json): its visitor gets 504.
export default async function handler(req, res) {
  await new Promise((resolve) => setTimeout(resolve, 6000));
  res.send('too late');
}
