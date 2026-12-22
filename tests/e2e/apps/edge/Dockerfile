# Scenarios 67's, 68's and 73's app: a tiny Python server that answers pages, an error, its request's headers, a stream of server-sent
# events and a WebSocket, so the edge in front of it can be checked for each.
FROM python:3.12-alpine
WORKDIR /app
# The whole repo: a version.txt or broken.txt a scenario commits goes with it (scenario 73).
COPY . .
EXPOSE 8080
CMD ["python3", "-u", "/app/server.py"]
