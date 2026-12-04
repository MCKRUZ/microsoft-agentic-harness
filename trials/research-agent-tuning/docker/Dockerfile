# The coding agent's container for one rewrite. Build it only with the project owner's go-ahead.
# The freeze records the built image's ID, and every rewrite runs that exact image, so a rebuild changes nothing
# silently. The launch command (trial/rewrite.py) adds the limits: no root, read-only file system, no added
# privileges, 2 CPUs, 4 GB, and one mounted folder.
FROM node:22-bookworm-slim

# The same Claude Code version the trial's options were checked against (2.1.329).
RUN npm install --global --no-audit --no-fund @anthropic-ai/claude-code@2.1.329 \
    && npm cache clean --force

ENV DISABLE_AUTOUPDATER=1 \
    CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC=1 \
    DISABLE_TELEMETRY=1

# The node image's own unprivileged user (uid 1000).
USER node
WORKDIR /work
