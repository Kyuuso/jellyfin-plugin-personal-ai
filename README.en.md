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

The response includes only approved sections. It groups episodes by series on each page of history, progress and favorites. Individual routes include `/AI/History`, `/AI/Progress`, `/AI/Favorites`, `/AI/Library`, `/AI/Profile`, `/AI/Stats` and the three feeds below. Pagination uses `?startIndex=0&limit=100` with a maximum of 200 per section. History means items marked as played, with their most recent playback date when available. Genre counts reflect distinct titles from the selected page of permitted personal data. Stats count watched movies and episodes across accessible libraries.

## What's new in 1.2

Existing keys retain their permissions. The new feeds keep individual episodes separate in `/AI/Context`.

- History and progress together enable `/AI/NextUp` using Jellyfin's next episode selection, including resumable episodes. They also add `LastPlayed` and `DaysSinceLastPlayed` to progress when known. Elapsed whole days alone do not prove abandonment.
- Library access includes `/AI/RecentlyAdded` for movies and episodes, newest first. It also adds `DateAdded` to movies and shows in `/AI/Library`. Jellyfin's creation date may reflect file creation, depending on server settings.
- `/AI/Ratings` requires the new, independent `AllRatings` permission. It lists rated movies, shows and episodes including those marked unplayed, without exposing playback or favorite status. It does not change the genre profile. To opt in, create a key with **Lista completa de mis valoraciones**, switch the agent to it and revoke the old one.
- `ProviderIds` identifies the item and `SeriesProviderIds` its visible parent show when available. Grouped shows use the show's IDs. Supported providers are TMDb, IMDb, TVDb, AniDB and AniList. `Id` and `SeriesId` are local to the server.

## Playback and scoped ratings

The original `Ratings` permission requires at least one of history, favorites or progress. It only adds votes to those authorized sections.

- History provides `PlayCount`. Jellyfin can count playback starts. Repeated starts do not prove completion or enjoyment. For grouped shows the counter sums distinct episodes on the page.
- History plus progress enables `SeriesProgress` with `WatchedEpisodes`, `TotalEpisodes`, `Percent` and `Completed`. Jellyfin counts the episodes available to that user across all pages, including for ongoing shows.
- History plus stats enables `Stats.MostPlayed`, the top ten watched movies and individual episodes by play count across accessible libraries. Stats alone returns totals only.
- `Ratings` adds `Rating` (0–10) and `Likes` on rated items in authorized personal sections. Jellyfin derives likes from ratings of at least 6.5. Treat missing values as unknown. Library never includes ratings. Episode details can also include `SeriesRating` and `SeriesLikes`. In grouped summaries the show's own rating stays separate from `AverageEpisodeRating` and `RatedEpisodes` on the page.
- `Profile.Genres` lists the percentage of distinct titles per genre as `SharePercent`. With explicit ratings, `RatedTitles`, `AverageRating`, `LikedTitles` and `DislikedTitles` refer to distinct movies and shows, never individual episode votes.

These rules also apply to `/AI/Context`.

## Revocation and privacy

Use **Revocar** to revoke a key at any time. Revocation cannot erase data an agent already saved. There is a limit of ten keys per account. Accounts restricted to specific devices cannot issue or use agent keys. The plugin checks disabled status, remote access and parental schedules on every read. Keep the private header out of proxy logs. Never put keys in query parameters.
