# Scenario 60's app: Neon's own driver (its 1.x, 0.10 and 0.7 lines) and @vercel/postgres, installed as an app has them,
# which reads a table through Gitberth's Neon stand-in with nothing but its connection strings and NODE_EXTRA_CA_CERTS
# (read.mjs). It prints what each way read, as one JSON line, and ends. Scenario 59 moves the same app in from Vercel
# as a server (server.mjs, build.mjs), built with Gitberth's own Dockerfile: this one isn't in its repo.
FROM node:22-slim
WORKDIR /app
COPY package.json ./
RUN npm install --no-audit --no-fund --ignore-scripts --omit=dev && npm ls --depth=1
COPY read.mjs ./
CMD ["node", "read.mjs"]
