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
COPY src/customer-billing-console/package.json ./src/customer-billing-console/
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

# Copy the console's dist/ and the nginx server snippet into the image.
#
# Named default.conf.template, not nginx.conf.template: the image's entrypoint
# renders /etc/nginx/templates/<name>.template to /etc/nginx/conf.d/<name>.conf,
# so the old name wrote conf.d/nginx.conf *beside* the stock conf.d/default.conf
# instead of replacing it. That stock file has its own `server { listen 80; }`, so
# it kept its claim on :80 and would have answered the console's port with the
# "Welcome to nginx" page.
COPY --from=0 /app/src/grid-ops-console/dist /usr/share/nginx/html
COPY src/grid-ops-console/default.conf.template /etc/nginx/templates/default.conf.template

# BASE_PATH (matching vite.config.ts's BASE_PATH) becomes the nginx-side prefix.
# It is baked in as a real, possibly-empty ENV rather than left unset: the
# image's 20-envsubst-on-templates.sh substitutes only the names it finds via
# ${!NGINX_*}, so an unset variable would leave a literal ${NGINX_BASE_PATH} in
# the rendered conf and nginx would fail to parse it. Set-but-empty substitutes
# to nothing, which is the root-path form every build here uses.
ARG BASE_PATH=""
ENV NGINX_BASE_PATH=${BASE_PATH}

# Render once at build time and validate it. `nginx -t` is the reason the previous
# config cannot regress silently: the old template's top-level `events {}`/`http {}`
# wrappers parse fine as a text file and fail only when nginx starts, which showed
# up as the compose service looping in `Restarting (1)` behind an entrypoint that
# had just printed "Configuration complete; ready for start up". Here the same
# mistake stops the build.
RUN envsubst '${NGINX_BASE_PATH}' \
      < /etc/nginx/templates/default.conf.template > /etc/nginx/conf.d/default.conf \
    && nginx -t

EXPOSE 80
CMD ["nginx", "-g", "daemon off;"]