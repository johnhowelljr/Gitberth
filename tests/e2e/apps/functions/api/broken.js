// Doesn't load: its visitor gets a short 500, never this file.
export default function handler(req, res) {
  const secret = 'functions-sample-source';
  res.send(secret
}
