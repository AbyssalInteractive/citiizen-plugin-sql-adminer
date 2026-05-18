# SQL Adminer — Citiizen Plugin

A Citiizen game-server plugin that exposes a tiny, password-less, **loopback-only**
web UI over the server's PostgreSQL database. Useful for inspecting tables, running
ad-hoc queries, and debugging during development.

> ⚠️ This plugin binds to `127.0.0.1` only. **Do not** forward its port publicly.

## What it does

- Spawns an embedded `HttpListener` on `http://127.0.0.1:<port>/`.
- Serves a single-page UI (HTML embedded in the assembly).
- Provides a small JSON API backed by `Npgsql` for listing tables and running SQL.

## Configuration

On first load, the plugin writes a default config to
`Servers/<name>/Plugins/sql-adminer/config.json`:

```json
{
  "ConnectionString": "",
  "Port": 8081,
  "Enabled": true
}
```

| Field              | Description                                                                   |
|--------------------|-------------------------------------------------------------------------------|
| `ConnectionString` | Full Npgsql connection string. Empty disables the plugin until you set one.   |
| `Port`             | Loopback HTTP port. Default `8081`.                                            |
| `Enabled`          | Master switch — toggle without removing the DLL.                              |

The Citiizen launcher's server-edit page lets you toggle plugins on/off without
touching this file.

## Install (manual)

Drop the contents of the release zip into:

```
<your-server>/Plugins/sql-adminer/
```

Then start the server. The plugin host loads it automatically.

## Install (via Citiizen launcher)

The Citiizen game's "Mes Serveurs" wizard picks this plugin up from the central
manifest at <https://github.com/AbyssalInteractive/citiizen-plugins>. Just check
the box during creation, or use the **Add plugin** button on an existing server's
edit page.

## Build from source

Requirements:
- .NET SDK 8.0+
- A reference to the `Citiizen.Api` NuGet package (already wired in the csproj).

```powershell
dotnet build sqlAdminer/sqlAdminer.csproj -c Release
```

The build output lands in `sqlAdminer/bin/Release/net8.0/`. To produce the
release zip the launcher consumes:

```powershell
pwsh ./scripts/package.ps1
```

## Releasing

This repo uses GitHub Actions to publish releases. To cut a new version:

1. Bump `<Version>` in `sqlAdminer/sqlAdminer.csproj` (or read it from the tag).
2. Push a tag matching `v*.*.*` (e.g. `v1.0.0`).
3. The workflow at `.github/workflows/release.yml` builds, zips, computes the
   SHA-256, and creates a GitHub Release with the zip attached.
4. Update the entry in [`AbyssalInteractive/citiizen-plugins/manifest.json`](https://github.com/AbyssalInteractive/citiizen-plugins/blob/main/manifest.json)
   with the new `version`, `downloadUrl`, and `sha256`.

## License

MIT — see [LICENSE](LICENSE).
