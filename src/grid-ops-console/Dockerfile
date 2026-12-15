FROM node:22-alpine AS build

WORKDIR /app

# Build-time VITE_* args: vite inlines these into the bundle at `yarn build`
# time (see vite.config.ts), so the running SPA needs no runtime env. They
# have no default here — a deployment that ships the SPA without setting them
# bakes in the localhost dev fallbacks and the SPA warns at build.
ARG VITE_GATEWAY_URL
ARG VITE_IDENTITY_URL
ARG VITE_CONSOLE_ORIGIN
ENV VITE_GATEWAY_URL=$VITE_GATEWAY_URL \
    VITE_IDENTITY_URL=$VITE_IDENTITY_URL \
    VITE_CONSOLE_ORIGIN=$VITE_CONSOLE_ORIGIN

# Copy the root manifests AND every workspace manifest, at the paths the root
# package.json declares them under. `yarn install --immutable` resolves the whole
# workspace tree before installing: with a declared workspace directory absent,
# Yarn has to rewrite yarn.lock to drop that workspace's resolutions, and
# --immutable forbids that (YN0028: "The lockfile would have been modified by
# this install"). Manifests first, sources second, so the install layer is cached
# against dependency changes only.
COPY package.json yarn.lock .yarnrc.yml ./
COPY src/grid-ops-console/package.json ./src/grid-ops-console/
COPY src/notification-service/package.json ./src/notification-service/
COPY e2e/package.json ./e2e/

# Activate Yarn 4.18.0 and install all workspaces immutably
RUN corepack enable && \
    corepack prepare yarn@4.18.0 --activate && \
    yarn install --immutable

# Copy the console workspace and build it
COPY src/grid-ops-console ./src/grid-ops-console
RUN yarn workspace grid-ops-console build

# Copy the notification service and build it
COPY src/notification-service ./src/notification-service
RUN yarn workspace notification-service build

# Production stage: serve the built bundle with nginx
FROM nginx:alpine AS production

# Copy the console's dist/ and nginx template into the image
COPY --from=0 /app/src/grid-ops-console/dist /usr/share/nginx/html
COPY src/grid-ops-console/nginx.conf.template /etc/nginx/templates/nginx.conf.template

# Substitute BASE_PATH via envsubst if set at container start.
# If BASE_PATH is empty, the template's root-path config stays active,
# matching the dev server and e2e suite default CONSOLE_URL.
ARG BASE_PATH
RUN if [ -n "$BASE_PATH" ]; then \
      NGINX_ENVSUBST_BASE_PATH=$BASE_PATH envsubst < /etc/nginx/templates/nginx.conf.template > /etc/nginx/conf.d/default.conf; \
    else \
      cp /etc/nginx/templates/nginx.conf.template /etc/nginx/conf.d/default.conf; \
    fi

EXPOSE 80
CMD ["nginx", "-g", "daemon off;"]