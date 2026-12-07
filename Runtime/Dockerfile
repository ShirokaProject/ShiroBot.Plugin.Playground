ARG PYTHON_IMAGE=public.ecr.aws/docker/library/python:3.12-slim@sha256:5b5fe805d367f8f5a359ded6ab2652b7f9a206453ee6ee789c0045ba6ec15016
FROM ${PYTHON_IMAGE}
LABEL org.opencontainers.image.title="Playground Linux runtime" \
      org.opencontainers.image.description="Shell, Python, Node.js and media tools for ShiroBot.Plugin.Playground" \
      org.opencontainers.image.source="https://github.com/ShirokaProject/ShiroBot.Plugin.Playground" \
      io.shiroka.playground.protocol="2"
RUN apt-get update && apt-get install -y --no-install-recommends \
    bash ca-certificates curl git jq zip unzip ffmpeg nodejs npm build-essential pkg-config \
    && rm -rf /var/lib/apt/lists/*
COPY --chmod=644 runner.py /sandbox_runner.py
COPY --chmod=644 proxy.py /sandbox_proxy.py
ENV PYTHONDONTWRITEBYTECODE=1 PYTHONUNBUFFERED=1 PIP_NO_CACHE_DIR=1 PIP_DISABLE_PIP_VERSION_CHECK=1
WORKDIR /workspace
ENTRYPOINT ["python", "/sandbox_runner.py"]
