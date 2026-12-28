# Arbiter

Arbiter is a headless, self-hosted Hybrid AI Control Plane in C#/.NET. It sits between a coding agent client (OpenCode) and local models / cloud AI providers, and focuses exclusively on the policy, routing, privacy, and unit-economics engine underneath: budget gates, MCP tool pruning, secret redaction, a 3-stage cascade router, one-way cloud escalation, and FinOps metering.

## Build

To build and test the project:

```bash
dotnet build
dotnet test
```

For more information about the project structure and tasks, see [docs/PLAN.md](docs/PLAN.md).