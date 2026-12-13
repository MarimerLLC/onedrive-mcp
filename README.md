# onedrive-mcp

An MCP server for Microsoft OneDrive, built for [RockBot](https://github.com/MarimerLLC/rockbot)
and [mini-RockBot](https://github.com/MarimerLLC/mini-rockbot).

File bytes travel through MCP and HTTP, never through a shared disk: downloads come back as MCP
embedded resources, and uploads arrive as base64 or as a staged attachment. Every path in the API
is a OneDrive path.

One deployment serves several Microsoft accounts (work/school and personal).

Status: 1.0.0, deployed on lhotkalake (namespace `onedrive-mcp`). Phase 6 (stash downloads over
25 MiB) is next.

- [docs/design.md](docs/design.md): design, tools and phase plan
- [docs/setup.md](docs/setup.md): app registration, configuration, sign-in, deployment
- [SKILL.md](SKILL.md): the usage guide published to the mcp-aggregator for this server

## Build and test

```bash
dotnet test OneDriveMcp.slnx
docker build -t onedrive-mcp .
```

## License

MIT. See [LICENSE](LICENSE).
