# Arbiter

Arbiter is a headless, self-hosted Hybrid AI Control Plane in C#/.NET. It sits between a coding agent client (OpenCode) and local models / cloud AI providers, and focuses exclusively on the policy, routing, privacy, and unit-economics engine underneath: budget gates, MCP tool pruning, secret redaction, a 3-stage cascade router, one-way cloud escalation, and FinOps metering.

## Build

To build and test the project:

```bash
dotnet build
dotnet test
```

## Run with Docker

Build the image directly:

```bash
docker build -t arbiter:local .
docker run --rm -p 127.0.0.1:5050:8080 \
  -v arbiter-data:/data \
  -e gateway__ollama__BaseUrl=http://host.docker.internal:11434 \
  -e OPENAI_API_KEY=sk-... \
  arbiter:local
```

Or use Docker Compose (recommended):

```bash
docker compose up --build -d
docker compose logs -f arbiter
curl http://127.0.0.1:5050/healthz
```

Stop and remove the container with `docker compose down` (add `-v` to also delete the persisted database volume).

The container exposes port `8080`; Compose publishes it on `127.0.0.1:5050` by default. Override with `ARBITER_PORT`. SQLite data is stored at `/data/arbiter.db` inside the named volume `arbiter-data`.

Configuration can be passed through Compose environment variables (or a local `.env` file next to `docker-compose.yml`):

| Variable | Default | Purpose |
| --- | --- | --- |
| `ARBITER_PORT` | `5050` | Host port mapped to container port `8080` |
| `GATEWAY_OLLAMA_BASE_URL` | `http://host.docker.internal:11434` | Ollama endpoint (host's Ollama from inside the container) |
| `GATEWAY_CLOUD_PROVIDER` | `openai` | Cloud provider: `openai` or `anthropic` |
| `OPENAI_BASE_URL`, `OPENAI_API_KEY`, `OPENAI_MODEL` | `https://api.openai.com/v1`, empty, `gpt-4.1-mini` | OpenAI-compatible cloud backend |
| `ANTHROPIC_BASE_URL`, `ANTHROPIC_API_KEY`, `ANTHROPIC_MODEL` | `https://api.anthropic.com/v1`, empty, `claude-sonnet-4-5` | Anthropic cloud backend |

Inside the container `127.0.0.1` refers to the container itself, so the Compose file maps Ollama to `host.docker.internal`. If Ollama runs elsewhere on your network, set `GATEWAY_OLLAMA_BASE_URL` to that address. For any other ASP.NET configuration key, use the `__` environment-variable form (e.g. `gateway__budget__MaxSessionSpendUsd`).

For more information about the project structure and tasks, see [docs/PLAN.md](docs/PLAN.md).
