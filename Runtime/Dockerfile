ARG PYTHON_IMAGE=public.ecr.aws/docker/library/python:3.12-slim@sha256:5b5fe805d367f8f5a359ded6ab2652b7f9a206453ee6ee789c0045ba6ec15016
FROM ${PYTHON_IMAGE}
LABEL org.opencontainers.image.title="Playground Python runtime" \
      org.opencontainers.image.description="Python execution worker for ShiroBot.Plugin.Playground" \
      org.opencontainers.image.source="https://github.com/ShirokaProject/ShiroBot.Plugin.Playground" \
      io.shiroka.playground.protocol="1"
COPY --chmod=644 runner.py /sandbox_runner.py
ENV PYTHONDONTWRITEBYTECODE=1 PYTHONUNBUFFERED=1 PIP_NO_CACHE_DIR=1 PIP_DISABLE_PIP_VERSION_CHECK=1
WORKDIR /workspace
ENTRYPOINT ["python", "/sandbox_runner.py"]
