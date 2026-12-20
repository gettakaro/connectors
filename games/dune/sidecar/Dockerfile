# syntax=docker/dockerfile:1
# Runtime image for the RELEASE tarball, where dist/ is already built.
FROM node:22-alpine
ENV NODE_ENV=production \
    TAKARO_DATA_DIR=/data \
    DUNE_ITEMS_FILE=/app/data/items.json \
    DUNE_ENTITIES_FILE=/app/data/entities.json
WORKDIR /app
COPY package*.json ./
RUN npm ci --omit=dev
COPY dist ./dist
COPY data ./data
COPY scripts ./scripts
# Optional: item descriptions from the community wiki. Every item and its name already ships in data/,
# so an offline build or a wiki outage only costs the descriptions (data/ATTRIBUTION.md).
RUN timeout 120 node scripts/gen-catalogue.mjs --out /app/data \
    || echo "catalogue: wiki not reachable, continuing without item descriptions"
RUN mkdir -p /data && chown -R node:node /data /app/data
USER node
VOLUME ["/data"]
HEALTHCHECK --interval=30s --timeout=5s CMD wget -qO- http://127.0.0.1:${SIDECAR_HEALTH_PORT:-18891}/health >/dev/null || exit 1
CMD ["node", "dist/index.js"]
