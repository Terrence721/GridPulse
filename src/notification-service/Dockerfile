# Build context: the repository root. notification-service is a Yarn workspace,
# so `yarn install` must run from the root with the shared manifests present
# (the workspaces list, the `catalog:` protocol in .yarnrc.yml, and yarn.lock).
# This mirrors the proven build in src/grid-ops-console/Dockerfile.
FROM node:22-alpine AS build

WORKDIR /app

# Root manifests AND every workspace manifest, at the paths the root package.json
# declares. `yarn install --immutable` resolves the whole workspace tree up front;
# a declared workspace directory that is absent makes Yarn rewrite yarn.lock to drop
# its resolutions, which --immutable forbids (YN0028). The e2e manifest is required
# for the same reason even though no e2e code runs here.
COPY package.json yarn.lock .yarnrc.yml ./
COPY src/notification-service/package.json ./src/notification-service/
COPY src/grid-ops-console/package.json ./src/grid-ops-console/
COPY src/customer-billing-console/package.json ./src/customer-billing-console/
COPY e2e/package.json ./e2e/
RUN corepack enable && \
    corepack prepare yarn@4.18.0 --activate && \
    yarn install --immutable

# The notification-service workspace and its build (tsc -p tsconfig.build.json).
COPY src/notification-service ./src/notification-service
RUN yarn workspace notification-service build

# Production stage: run the compiled Node bundle.
FROM node:22-alpine AS production

WORKDIR /app

# node_modules, pruned to the runtime dependencies of this one workspace.
# notificationConsumer.ts imports kafkajs and @kafkajs/confluent-schema-registry at
# runtime, so dist/ alone would start and then throw MODULE_NOT_FOUND the first time
# it handled a message. `workspaces focus --production` keeps just those two (plus
# their transitive deps) and drops the 289 dev-only packages vite/vitest pull in.
COPY --from=build /app/package.json /app/yarn.lock /app/.yarnrc.yml ./
COPY --from=build /app/src/notification-service/package.json ./src/notification-service/
COPY --from=build /app/src/grid-ops-console/package.json ./src/grid-ops-console/
COPY --from=build /app/src/customer-billing-console/package.json ./src/customer-billing-console/
COPY --from=build /app/e2e/package.json ./e2e/
RUN corepack enable && \
    corepack prepare yarn@4.18.0 --activate && \
    yarn workspaces focus notification-service --production && \
    rm -rf /app/.yarn

COPY --from=build /app/src/notification-service/dist ./dist

# The service's own HTTP health endpoint (index.ts startHealthServer) reads
# services__notification-service__http__0 and defaults to 8080 when unset.
EXPOSE 8080
CMD ["node", "dist/index.js"]
