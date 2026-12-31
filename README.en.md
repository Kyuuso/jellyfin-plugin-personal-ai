# Jellyfin Personal Sync & AI

Personal keys for AI agents, sync between Jellyfin servers, Seerr requests and a yearly summary for each user. Everything new in 2.0 is off by default.

Version 2.0 adds [availability checks before Seerr requests](docs/SEERR.md#antes-de-pedir-una-copia). Agents with the separate availability permission can look up copies, video quality and individual episodes across authorized accounts. When a copy exists or a server cannot be checked, only the account owner can approve the request in Jellyfin.

It also links Jellyfin accounts, with permissions for each direction and library. An administrator adds the servers in **Dashboard → Personal Sync & AI**. If both administrators turn it on, the accounts of someone who uses the same Trakt on both servers are [linked by themselves](docs/LOCAL-SYNC.md#vincular-solas-las-cuentas-por-trakt), without the Trakt plugin for Jellyfin. It includes Quick Connect for servers without the plugin, optional Trakt, AniList and MyAnimeList connections, and Letterboxd CSV files. On AniList and MyAnimeList, every anime season, film and special goes to its own entry, thanks to [anibridge-mappings](https://github.com/anibridge/anibridge-mappings) (MIT). The providers have only been tested with simulated responses. See the [setup and limitations](docs/LOCAL-SYNC.md), in Spanish, before turning it on.

The section in the profile is called **Jellyfin Personal Sync & AI**. Up to 1.5 it was **Integraciones de IA**. The catalog and the list of plugins still use **Personal AI**. The `/AI` routes and data directory are unchanged.

[Español](README.md) · [Releases](https://github.com/Kyuuso/jellyfin-plugin-personal-ai/releases)

Give a recommendation agent a personal key for your own Jellyfin profile. Each agent can read only the categories you select. Optionally authorize proposals for changes you review and confirm in Jellyfin Web. No server API key or account password is required. The plugin does not contact an AI provider.

## Seerr requests

Administrators can [configure Seerr and review API examples](docs/SEERR.md). Each user chooses whether an agent can propose requests for review, submit requests directly, or check the status of the requests made here. All three options default to off. Existing keys retain their original permissions. Requests use the linked user's Seerr account. The profile and authorized agents can check the remaining movie and season quotas.

## Wrapped

A yearly summary of what each user watches and listens to, with screens that can be shared as images or with a link, and watched as a video in other apps. It is off by default. Each user turns it on in their profile, under **Wrapped · Tu resumen del año**, and sees only their own. The server administrator can see the one of anyone who has it on.

- **What is stored:** one line for each film, episode or song played, with its title, genres, IDs, date, seconds really watched, length, whether it was finished, and the device name. No IP address. Pauses and jumps do not count. Less than 60 seconds, or 30 for a song, is not stored.
- **Where:** in `DataPath/personal-ai/wrapped/<user id>/<year>.jsonl`, with the preferences in `settings.json`. Nothing leaves the server, except what each user shares.
- **When it can be seen:** each year appears once it has ended.
- **Ranking:** video hours of those who have it on, without names. It needs at least three people. In a small group, someone could still guess whose they are.
- **Sharing with a link:** **Crear enlace**, inside the Wrapped, gives an address that opens without an account. It shows the same screens, without the ranking or the latest hour. Whoever has it sees the name, the titles and the hours watched. It ends after 30 days and can be withdrawn earlier in the profile. It also stops when the checkbox is cleared or the data is erased. Creating it again updates the screens and keeps the address. The administrator sees every link and can withdraw it. Only the pictures and the video are stored, in `DataPath/personal-ai/wrapped/links`. To open it from outside, Jellyfin must be reachable from the Internet.
  - Whoever opens it can also play the music and download a vertical video of the screens. The buttons appear when the server has finished it, usually in less than a minute. It needs no account, and the link gives no access to the library. Links made before 2.1.1 do not have them until they are created again.
- **Watching it in Moonfin and other apps:** **Vídeo para mis apps**, inside the Wrapped, makes a video with the same screens and their music. It appears on the home screen as one more library, **Wrapped de** and the name of the user, with nothing to install in the app. Tested in the web versions of Jellyfin and Moonfin 3.2.0. Apps that do not show Jellyfin channels will not show it.
  - It only appears in the account of its owner, which needs access to channels. If an account lacks it, the administrator's profile says so and offers **Dar acceso**, which opens only its own one. It cannot be chosen in the dashboard, because Jellyfin only lists there the channels of the administrator. For the same reason, saving the **Access** tab of that person later without checking all channels takes it away, and it has to be given again. As with any Jellyfin video, whoever knows its internal ID could open it.
  - It does not update by itself: making it again replaces the one of that year. It is removed in the profile, by clearing the checkbox or by erasing the data. Watching it does not count in the Wrapped.
  - Jellyfin's ffmpeg makes it, one at a time and with low priority. It is stored in `DataPath/personal-ai/wrapped/videos`. People without an account have theirs in their link.
  - **Automatic every year:** the scheduled task **Crear los vídeos del Wrapped** makes the one of the last finished year for anyone who has the Wrapped on and does not have it. It checks every night at 4:00, so the videos of a year arrive on 1 January, or the first night that the server is on. It does so once for each person and year: if someone removes theirs, it does not come back. It uses the time zone of the server, which in Docker is UTC unless `TZ` says otherwise. It can be run, moved or disabled in **Dashboard → Scheduled Tasks → Personal AI**.
  - **Earlier years:** in the same place, **Crear los vídeos del Wrapped de todos los años** makes the missing ones of every finished year, also those that someone removed. It has no schedule, and only an administrator can run it.
  - The administrator can make the one of anyone who has the Wrapped on: with **Vídeo para sus apps**, inside the Wrapped of that person, or with **Crear el vídeo de** and the year **para los demás**, in the administrator's own profile, which makes the missing ones. Each video only appears in the account of its owner, who is the one that can remove it.
- **Letting an agent send it:** when creating a key, check **Ver y descargar los vídeos de mi Wrapped** (`Wrapped`). It is off by default, and earlier keys do not have it. The agent only gets the videos of the account that created the key, even when that is an administrator. It cannot make or remove them.
  - It is the same video that the apps show: unlike a link, it includes the ranking and the latest hour. Keep that in mind if the agent is going to post it in a group.
  - `GET /AI/WrappedVideos` returns `Enabled` and, in `Videos`, the `Year`, `Seconds`, `Size` in bytes and creation date (`Made`) of each one. `GET /AI/WrappedVideos/2025` downloads the MP4 of that year, or returns 404 when it has not been made. Both use the `X-AI-Key` header and take no URL parameters.
- **Music:** **Poner música** uses the most played song of the year or, without one, the theme song (`theme.mp3`) of what was watched the most. With neither, there is no button. A link plays the same one, inside its video.
- **How to erase it:** **Borrar mis datos** removes every year and the user's rows in the import file. It cannot be undone. Clearing the checkbox stops recording and hides the Wrapped, also from the administrator, until it is checked again. What was saved is kept. Deleting a Jellyfin account erases its data too. If the plugin was not running then, it does so once the account has been missing from Jellyfin for 30 days.

To import an older history, the administrator can leave `DataPath/personal-ai/wrapped/import.jsonl`, with one JSON line for each playback:

```json
{"User":"00000000000000000000000000000000","Id":"source:1","Group":"source:1","Item":null,"Type":"Movie","Title":"Example","Series":null,"SeriesItem":null,"Season":null,"Episode":null,"Year":2023,"Genres":["Drama"],"ProviderIds":{"Imdb":"tt0000000"},"Start":"2025-03-01T20:00:00Z","Seconds":4500,"Runtime":5400,"Finished":false,"Device":"TV"}
```

`User` is the Jellyfin account ID, not its name. `Id` prevents importing a row twice, and `Group` joins the pieces of one playback. `Type` is `Movie`, `Episode` or `Audio`. In an episode, `ProviderIds` are those of the series. A song also has `Artist` and `Album`. `Start` needs a time zone. When `Runtime` is `null`, `Seconds` cannot exceed four hours.

**People without a Jellyfin account.** Use `Person` instead of `User`, with a different name for each one. The administrator sees them in their own profile and can send them the images or a link. They need no account, and they are not in the ranking. Their data is only in that file: to remove someone, remove their lines. Their link stops working then. Tell them before using their history.

Each user imports their own rows when they turn the Wrapped on, only from before that moment. After leaving a newer file, restart Jellyfin to add what is missing. What someone erased does not come back. The log only has counts, without titles or names. Importing never changes watched states, ratings or favorites. The file holds everyone's history, so protect it and delete it when it is no longer needed.

## Server setup

1. Use Jellyfin 12.4 with [File Transformation](https://github.com/IAmParadox27/jellyfin-plugin-file-transformation) enabled. The web profile hook was tested with version 3.0.3.0.
2. Open **Dashboard → Plugins → Repositories**. Add **Personal AI** using this URL.

   ```text
   https://raw.githubusercontent.com/Kyuuso/jellyfin-plugin-personal-ai/main/manifest.json
   ```

3. Open **Catalog**, install **Personal AI**, restart Jellyfin, and refresh Jellyfin Web. Keep the repository enabled to receive updates.

## Connect an agent

Open **Profile → Jellyfin Personal Sync & AI** in Jellyfin Web. The current controls are in Spanish. Unfold **Claves para agentes de IA**, enter a name, choose permissions and press **Crear clave**. Copy your connection details once and keep the key in the agent's secret store. Use HTTPS for remote access. The agent must support custom HTTP headers.

```http
GET /AI/Context
X-AI-Key: <personal key>
```

The response includes only approved sections. It groups episodes by series on each page of history, progress and favorites. Individual routes include `/AI/History`, `/AI/Progress`, `/AI/Favorites`, `/AI/Library`, `/AI/Profile`, `/AI/Stats` and the three feeds below. Pagination uses `?startIndex=0&limit=100` with a maximum of 200 per section. History means items marked as played, with their most recent playback date when available. Genre counts reflect distinct titles from the selected page of permitted personal data. Stats count watched movies and episodes across accessible libraries.

## Importing preferences

When updating to 2.0, existing keys keep their permissions. Back up the Jellyfin data first. Keys from before 1.5 stay read-only. For imports, create a new key with **Catálogo** and the proposal permissions you want. Authorizing proposals does not grant read access to viewing history or ratings. The agent converts exports from MovieLens, Trakt, AniList or MyAnimeList into the JSON below. No external service credentials are needed by the plugin.

1. Send HTTPS requests with `X-AI-Key` and `Content-Type: application/json`. Both routes require `Library`.
2. Use `POST /AI/Match` with `{"Items":[{"Type":"Movie","ProviderIds":{"Imdb":"tt0133093"}}]}` for a read-only lookup.
3. Use `POST /AI/Imports` with 1–200 items and an optional source label. For example, a MovieLens rating of 4.5 out of 5 becomes 9 out of 10.

```json
{"Source":"MovieLens","Items":[{"Type":"Movie","ProviderIds":{"Imdb":"tt0133093"},"Rating":9,"Favorite":true}]}
```

Each row needs `Type` (Movie, Series or Episode) and a local Jellyfin `Id` or the item's own `ProviderIds`. All supplied IDs must agree. Convert source-specific IDs to recognized provider IDs first. Use episode IDs for episodes. The agent receives a proposal ID if any rows matched, counts, zero-based results and the `Status` of the batch: `Pending` while it waits for the owner, `Applied`, or `Applying` when it was interrupted. With `WriteDirectly`, a batch that cannot be applied stays `Pending`. Do not send it again, tell the user. Unmatched, ambiguous and duplicate items are skipped. Two versions of a film in different libraries count as one when marking it watched or unwatched: the main one is used and the other is a duplicate. The response never reveals previous preferences.

- `WriteRatings` accepts one of `Rating` (0–10), `Likes` (true maps to 10, false to 1) or `ClearRating: true`.
- `WriteFavorites` accepts `Favorite` (boolean).
- `WritePlayed` accepts `Played` on movies and individual episodes. Changing watched status resets the resume point. Marking watched ensures at least one play without inventing a date. Marking unwatched clears the date and play count.
- `WriteDirectly` applies those changes at once, without waiting for the owner. It is off by default and needs at least one of the other three. Only the owner can undo them, while the batch is among the last 30.

Omitted fields are preserved. In **Perfil → Jellyfin Personal Sync & AI → Importaciones e historial**, choose **Actualizar → Revisar**. Only the owner can confirm or reject a pending batch. Use **Ver cambios → Deshacer cambios** to undo it, including after revocation. Deleting a record removes the undo option. Changed access, identity or conflicting edits block the confirmation (409). Undoing leaves alone the titles that were deleted or changed since then, and undoes the rest. Writes are per item. Interrupted batches can be undone from the same panel.

Requests are limited to 256 KiB. Invalid rows (400) and missing permissions (403) reject the request. Up to ten open batches are allowed per account (429). Pending batches expire after seven days or on key revocation. Protect `DataPath/personal-ai/imports` and backups. The journal stores titles and changes for up to 30 completed batches ordered by review date.

## Read feeds

Existing keys retain their permissions. The new feeds keep individual episodes separate in `/AI/Context`.

- History and progress together enable `/AI/NextUp` using Jellyfin's next episode selection, including resumable episodes. They also add `LastPlayed` and `DaysSinceLastPlayed` to progress when known. Elapsed whole days alone do not prove abandonment.
- Library access includes `/AI/RecentlyAdded` for movies and episodes, newest first. It also adds `DateAdded` to movies and shows in `/AI/Library`. Jellyfin's creation date may reflect file creation, depending on server settings.
- `/AI/Ratings` requires the new, independent `AllRatings` permission. It lists rated movies, shows and episodes including those marked unplayed, without exposing playback or favorite status. It does not change the genre profile. To opt in, create a key with **Lista completa de mis valoraciones**, switch the agent to it and revoke the old one.
- `ProviderIds` identifies the item and `SeriesProviderIds` its visible parent show when available. Grouped shows use the show's IDs. Supported providers are TMDb, IMDb, TVDb, AniDB, AniList and MyAnimeList (`Mal`). `Id` and `SeriesId` are local to the server.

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
