FROM python:3.12-slim

ENV PYTHONDONTWRITEBYTECODE=1 \
    PYTHONUNBUFFERED=1 \
    PIP_NO_CACHE_DIR=1

WORKDIR /app

COPY server/requirements.txt ./
RUN pip install --no-cache-dir -r requirements.txt

COPY server/ ./

RUN groupadd --system editorapp \
    && useradd --system --gid editorapp editorapp \
    && chown -R editorapp:editorapp /app
USER editorapp

EXPOSE 44753

CMD ["waitress-serve", "--listen=0.0.0.0:44753", "--threads=4", "router:app"]
