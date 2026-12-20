# Personal AI for Jellyfin

[Español](README.md) · [Releases](https://github.com/Kyuuso/jellyfin-plugin-personal-ai/releases)

Give a recommendation agent a read-only key for your own Jellyfin profile. Each agent can access only the categories you select. No server API key or account password is required. The plugin does not contact an AI provider.

## Server setup

1. Use Jellyfin 12.4 with [File Transformation](https://github.com/IAmParadox27/jellyfin-plugin-file-transformation) enabled. The web profile hook was tested with version 3.0.3.0.
2. Open **Dashboard → Plugins → Repositories**. Add **Personal AI** using this URL.

   ```text
   https://raw.githubusercontent.com/Kyuuso/jellyfin-plugin-personal-ai/main/manifest.json
   ```

3. Open **Catalog**, install **Personal AI**, restart Jellyfin, and refresh Jellyfin Web. Keep the repository enabled to receive updates.

## Connect an agent

Open **Profile → Integraciones de IA** in Jellyfin Web. The current controls are in Spanish. Enter a name, choose permissions and press **Crear clave**. Copy your connection details once and keep the key in the agent's secret store. Use HTTPS for remote access. The agent must support custom HTTP headers.

```http
GET /AI/Context
X-AI-Key: <personal key>
```

The response groups episodes by series within each page and includes only the approved sections. Individual routes are `/AI/History`, `/AI/Progress`, `/AI/Favorites`, `/AI/Library`, `/AI/Profile` and `/AI/Stats`. Pagination uses `?startIndex=0&limit=100` with a maximum of 200 per section. History means items marked as played, with their most recent playback date when available. Genre counts reflect distinct titles from the selected page of permitted personal data. Stats count watched movies and episodes across accessible libraries.

Use **Revocar** to revoke a key at any time. Revocation cannot erase data an agent already saved. There is a limit of ten keys per account. Accounts restricted to specific devices cannot issue or use agent keys. The plugin checks disabled status, remote access and parental schedules on every read. Keep the private header out of proxy logs. Never put keys in query parameters.
