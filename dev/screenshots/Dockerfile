# The runner of the README pictures (dev/screenshots.sh): Playwright with Chromium (the image brings the browser), the spec comes in by a volume.
# The image's version and the one in package.json must be the same.
FROM mcr.microsoft.com/playwright:v1.65.1-noble
WORKDIR /opt/shots
COPY package.json package-lock.json ./
RUN npm ci --no-audit --no-fund
ENTRYPOINT ["/opt/shots/node_modules/.bin/playwright", "test"]
