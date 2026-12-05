# The runner of the README pictures (dev/screenshots.sh): Playwright with Chromium (the image brings the browser), the spec comes in by a volume.
# The version below and the image's must be the same (no package.json in the repository: CODE-06).
FROM mcr.microsoft.com/playwright:v1.65.1-noble
WORKDIR /opt/shots
RUN npm install --no-save --no-audit --no-fund @playwright/test@1.65.1
ENTRYPOINT ["/opt/shots/node_modules/.bin/playwright", "test"]
