# Build context: the repository root. notification-service is a Yarn workspace,
# so `yarn install` must run from the root with the shared manifests present
# (the workspaces list, the `catalog:` protocol in .yarnrc.yml, and yarn.lock).
# This mirrors the proven build in src/grid-ops-console/Dockerfile.
FROM node:22-alpine AS build

WORKDIR /app

# Root manifests for an immutable install of the whole workspace tree.
COPY package.json yarn.lock .yarnrc.yml ./
RUN corepack enable && \
    corepack prepare yarn@4.18.0 --activate && \
    yarn install --immutable

# The notification-service workspace and its build (tsc -p tsconfig.build.json).
COPY src/notification-service ./notification-service
RUN yarn workspace notification-service build

# Production stage: run the compiled Node bundle.
FROM node:22-alpine AS production

WORKDIR /app
COPY --from=build /app/notification-service/dist ./dist

# The service's own HTTP health endpoint (index.ts startHealthServer) reads
# services__notification-service__http__0 and defaults to 8080 when unset.
EXPOSE 8080
CMD ["node", "dist/index.js"]
