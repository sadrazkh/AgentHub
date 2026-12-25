# One employee's workspace: the unmodified T3 Code server plus the vendors' own CLIs.
# The image is the version. To update a CLI, change its ARG and run `agenthub.sh update`.
ARG NODE_IMAGE=node:24.24.0-trixie-slim
FROM ${NODE_IMAGE}

ARG T3_VERSION=0.1.17
ARG CLAUDE_CODE_VERSION=2.1.352
ARG CODEX_VERSION=0.180.0
# Google's installer always takes the newest release. To stay on a known one, this uses the address and checksum its
# manifest gives (https://antigravity-cli-auto-updater-974169037036.us-central1.run.app/manifests/linux_amd64.json).
ARG AGY_RELEASE=1.6.4-4620199824064512
ARG AGY_SHA512_AMD64=ec5844c3130cd78b9ccdb10ec9bf6f6ec960933b4cc3efe7c23c6a80b4635591d2a4b3cc9d8e25c5afe0b60adddca3452cbea67112bade42f09240ad5e1d3272
ARG AGY_SHA512_ARM64=4ccca64dd7eb8aafcc0513350f4d7f3b46c71c2a71751eca329a0c492b4c59fe627d9e741786dcba0fb02c70143747392eb1380573ce0629690868afee409265

SHELL ["/bin/bash", "-euo", "pipefail", "-c"]

# libnss-extrausers: the container runs as a uid the image does not know; the runner adds its name before the start.
RUN apt-get update \
 && apt-get install -y --no-install-recommends \
      build-essential bzip2 ca-certificates curl fd-find file git git-lfs jq less libnss-extrausers nano \
      openssh-client pkg-config procps python3 python3-pip python3-venv ripgrep sqlite3 tree unzip wget xz-utils zip \
 && rm -rf /var/lib/apt/lists/* \
 && ln -s /usr/bin/fdfind /usr/local/bin/fd \
 && sed -i -E 's/^(passwd|group):.*/& extrausers/' /etc/nsswitch.conf \
 && grep -q '^passwd:.*extrausers' /etc/nsswitch.conf \
 && mkdir -p /var/lib/extrausers && touch /var/lib/extrausers/passwd /var/lib/extrausers/group

# T3 Code: the release archive its installer uses, unpacked where a user's home does not hide it.
RUN case "$(dpkg --print-architecture)" in amd64) arch=x64 ;; arm64) arch=arm64 ;; *) echo "unsupported architecture" >&2; exit 1 ;; esac \
 && base="https://github.com/pingdotgg/t3code/releases/download/v${T3_VERSION}" \
 && archive="t3-${T3_VERSION}-linux-${arch}.tar.gz" \
 && cd /tmp && curl -fsSLO --retry 3 "${base}/${archive}" && curl -fsSLO --retry 3 "${base}/SHA256SUMS" \
 && grep -E " \*?${archive}\$" SHA256SUMS | sha256sum -c - \
 && mkdir -p /opt/t3 && tar -xzf "${archive}" -C /opt/t3 --strip-components=1 --no-same-owner \
 && rm "${archive}" SHA256SUMS \
 && printf '#!/bin/sh\nexec /opt/t3/t3 "$@"\n' > /usr/local/bin/t3 && chmod 755 /usr/local/bin/t3 \
 && HOME=/tmp/home t3 --version && rm -rf /tmp/home

RUN npm install -g --no-fund --no-audit "@anthropic-ai/claude-code@${CLAUDE_CODE_VERSION}" "@openai/codex@${CODEX_VERSION}" \
 && npm cache clean --force \
 && HOME=/tmp/home claude --version && HOME=/tmp/home codex --version && rm -rf /tmp/home /root/.npm

RUN case "$(dpkg --print-architecture)" in \
      amd64) path=linux-x64/cli_linux_x64 sum="${AGY_SHA512_AMD64}" ;; \
      arm64) path=linux-arm/cli_linux_arm64 sum="${AGY_SHA512_ARM64}" ;; \
    esac \
 && cd /tmp && curl -fsSL --retry 3 -o agy.tar.gz "https://storage.googleapis.com/antigravity-public/antigravity-cli/${AGY_RELEASE}/${path}.tar.gz" \
 && echo "${sum}  agy.tar.gz" | sha512sum -c - \
 && tar -xzf agy.tar.gz --no-same-owner antigravity && install -m 755 antigravity /usr/local/bin/agy && rm agy.tar.gz antigravity \
 && HOME=/tmp/home AGY_CLI_DISABLE_AUTO_UPDATE=true agy --version && rm -rf /tmp/home

# T3 Code refuses to start with a policy it does not accept, so the build checks it.
COPY etc/ /etc/
COPY entrypoint.sh /usr/local/bin/agenthub-entrypoint
COPY seed-home.py /usr/local/lib/agenthub/seed-home.py
RUN chmod 755 /etc /usr/local/bin/agenthub-entrypoint \
 && chmod -R go-w,a+rX /etc/gitconfig /etc/t3code /etc/codex /etc/profile.d /usr/local/lib/agenthub \
 && HOME=/tmp/home t3 policy check /etc/t3code/policy.json && rm -rf /tmp/home \
 && printf '\n[ -r /etc/profile.d/agenthub.sh ] && . /etc/profile.d/agenthub.sh\n' >> /etc/bash.bashrc

# Own tools go to ~/.local, after the image's folders, so they never replace the CLIs above.
ENV HOME=/home/dev USER=dev SHELL=/bin/bash LANG=C.UTF-8 \
    PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin:/home/dev/.local/bin \
    NPM_CONFIG_PREFIX=/home/dev/.local NPM_CONFIG_UPDATE_NOTIFIER=false \
    T3CODE_HOME=/home/dev/.t3 T3CODE_NO_BROWSER=true \
    DISABLE_UPDATES=1 DISABLE_AUTOUPDATER=1 DISABLE_TELEMETRY=1 DISABLE_ERROR_REPORTING=1 \
    AGY_CLI_DISABLE_AUTO_UPDATE=true

WORKDIR /home/dev
EXPOSE 3773
HEALTHCHECK --interval=30s --timeout=5s --start-period=90s --start-interval=1s --retries=3 \
  CMD ["curl", "-fsS", "-o", "/dev/null", "--max-time", "4", "http://127.0.0.1:3773/.well-known/t3/environment"]
# The runner sets the real uid. This keeps a container started by hand from running as root.
USER 1000:1000
ENTRYPOINT ["/usr/local/bin/agenthub-entrypoint"]
