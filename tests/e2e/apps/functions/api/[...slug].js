// A catch-all: every /api/... address no other function answers.
module.exports = (req, res) => {
  res.json({ slug: req.query.slug });
};
