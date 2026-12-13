# onedrive-mcp

An MCP server for Microsoft OneDrive, built for [RockBot](https://github.com/MarimerLLC/rockbot)
and [mini-RockBot](https://github.com/MarimerLLC/mini-rockbot).

File bytes travel through MCP and HTTP, never through a shared disk: downloads come back as MCP
embedded resources, and uploads arrive as base64 or as a staged attachment. Every path in the API
is a OneDrive path.

One deployment serves several Microsoft accounts (work/school and personal).

Status: design. See [docs/design.md](docs/design.md).

## License

MIT. See [LICENSE](LICENSE).
