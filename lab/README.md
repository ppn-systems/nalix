# Nalix.Harness

Performance and protocol workbench for Nalix, consuming core `Nalix.*` libraries via NuGet (`14.4.5`) and `Nalix.Observability` via compiled extension DLLs in `libs/`.

## Layout

- `contracts/` — Shared wire protocol (`WireHello`, `PingFixed`, `EchoPayload`, `Session`/`State`, `Groups`, `BurstStream`, `ServerControl`).
- `server/` — Native AOT dual-transport (`TCP` + `WebSocket /ws/`) `Nalix.Harness.Host` (outputs `Harness.Host.exe`) with `UseSecureConnections`, `UseSessions`, `UseGroups`, `UseObservability`, middleware pipeline, and supervisor reload/restart/shutdown.
- `socket/` — Reusable client SDK and multi-connection `WorkloadRunner` (`Nalix.Harness.Socket`).
- `app/` — Avalonia 12 Desktop Workbench (`Nalix.Harness.Desktop`, outputs `Harness.exe` under `lab/artifacts/bin/Nalix.Harness.Desktop/release/Harness.exe`), including the unified **Server Config** studio to inspect, preset, hot-reload, or rebuild remote `server.ini` and CIDR access lists over AEAD.
- `deploy/` — Native AOT `host.Dockerfile`, `docker-compose.yml` (with optional `--profile auto-pull` Watchtower), and `.env.example`.
- `libs/` — Extension DLLs (`Nalix.Observability.dll`, `Nalix.Observability.Contracts.dll`).

## Build & Run

Run `dotnet` commands sequentially because all projects share `lab/artifacts/`:

```powershell
dotnet build lab/Nalix.Harness.slnx -c Release
dotnet run --project lab/server/Nalix.Harness.Host/Nalix.Harness.Host.csproj -c Release
dotnet run --project lab/app/Nalix.Harness.Desktop/Nalix.Harness.Desktop.csproj -c Release

# Native AOT standalone binaries (win-x64):
dotnet publish lab/server/Nalix.Harness.Host/Nalix.Harness.Host.csproj -c Release -r win-x64
dotnet publish lab/app/Nalix.Harness.Desktop/Nalix.Harness.Desktop.csproj -c Release -r win-x64
```

On a Linux server with auto-pull enabled:

```bash
docker compose -f lab/deploy/docker-compose.yml --profile auto-pull up -d
```

## CI & Release (`lab.yml`)

`.github/workflows/lab.yml` is strictly manual (`workflow_dispatch` only — never runs automatically on push, tag, PR, or release):

- **Host Docker (`host-image`)**: Builds a minimal chiseled Native AOT image from `lab/deploy/docker/host.Dockerfile` (`ghcr.io/<owner>/nalix-harness-host`), runs a container boot smoke test, and optionally pushes to GHCR (`push_host_image`).
- **Desktop AOT (`desktop-aot` + `release-desktop`)**: Publishes stripped Native AOT `Nalix.Harness.Desktop` (`Harness`) archives for `win-x64`, `linux-x64`, and `osx-arm64`, and optionally uploads `Nalix.Harness.Desktop-<rid>.zip` + `SHA256SUMS.harness.txt` to the latest draft release (or `release_tag`).
