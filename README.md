# Jellyfin Personal Sync & AI

Claves personales para agentes de IA, sincronización entre servidores de Jellyfin, peticiones en Seerr y un resumen anual para cada usuario. Lo nuevo de la 2.0 viene desactivado.

La 2.0 [consulta la disponibilidad antes de pedir contenido](docs/SEERR.md#antes-de-pedir-una-copia). La IA puede localizar películas, calidades y episodios por identificador en tus cuentas autorizadas. Si ya hay una copia o algún servidor no responde, el perfil te permite decidir antes del envío a Seerr.

También permite vincular cuentas de Jellyfin con permisos por dirección y biblioteca. Los servidores se añaden en **Panel de control → Personal Sync & AI**. Si los administradores lo activan, las cuentas de quien usa el mismo Trakt en los dos servidores [se vinculan solas](docs/LOCAL-SYNC.md#vincular-solas-las-cuentas-por-trakt), sin el plugin de Trakt para Jellyfin. Incluye Conexión rápida para servidores sin plugin, Trakt, AniList, MyAnimeList y CSV de Letterboxd. En AniList y MyAnimeList, cada temporada, película y especial de anime va a su ficha gracias a [anibridge-mappings](https://github.com/anibridge/anibridge-mappings) (MIT). Los proveedores externos solo se han probado con respuestas simuladas. Consulta la [configuración y los límites](docs/LOCAL-SYNC.md) antes de activarla.

El apartado del perfil se llama **Jellyfin Personal Sync & AI**. Hasta la 1.5 era **Integraciones de IA**. En el catálogo y en la lista de plugins sigue siendo **Personal AI**. Las rutas `/AI` y el directorio de datos se conservan.

**Jellyfin 12.4 · .NET 10 · [Descargas](https://github.com/Kyuuso/jellyfin-plugin-personal-ai/releases) · [English](README.en.md)**

Desde su perfil web, cada usuario crea claves independientes para agentes y puede revocarlas. No se comparte nada antes de crear una clave. La clave personal se muestra una sola vez. No se admite una clave de administrador de Jellyfin para gestionar las autorizaciones.

Las consultas son de solo lectura y respetan las bibliotecas de la cuenta. Cada clave puede incluir historial, favoritos, contenido en curso, catálogo, estadísticas y valoraciones opcionales. El resumen agrupa los episodios por serie. El agente realiza las recomendaciones y cualquier búsqueda externa. El plugin no llama a servicios de IA.

**Al actualizar a 2.0**, las claves existentes conservan sus permisos. Haz antes una copia de seguridad de los datos de Jellyfin. Las claves anteriores a la 1.5 siguen siendo de solo lectura. Para importar gustos, crea una clave nueva con **Catálogo** y los permisos de propuesta que necesites. Cada lote requiere tu confirmación en Jellyfin Web. Las recomendaciones habituales siguen funcionando sin activar las importaciones.

## Instalar desde el catálogo de Jellyfin

1. Instala y activa [File Transformation](https://github.com/IAmParadox27/jellyfin-plugin-file-transformation) para que aparezca la sección del perfil. Probado con la versión 3.0.3.0.
2. En **Panel de control → Plugins → Repositorios**, añade un repositorio llamado **Personal AI** con esta URL.

   ```text
   https://raw.githubusercontent.com/Kyuuso/jellyfin-plugin-personal-ai/main/manifest.json
   ```

3. En **Catálogo**, busca **Personal AI**, instala la versión compatible y reinicia Jellyfin. Recarga la web sin caché.
4. Conserva el repositorio para recibir nuevas versiones mediante el actualizador de Jellyfin. La URL del manifiesto se mantiene entre versiones.

## Conectar un agente

1. Abre Jellyfin Web desde la dirección HTTPS que utilizará el agente. Entra en **Menú de usuario → Perfil → Jellyfin Personal Sync & AI**.
2. Despliega **Claves para agentes de IA**, escribe el nombre del agente, marca los permisos deseados y pulsa **Crear clave**. No hay permisos preseleccionados.
3. Usa **Copiar conexión**. Configura el agente con la URL de `GET /AI/Context` y la cabecera `X-AI-Key`. Guarda la clave como secreto en el agente. Evita ponerla en la URL o en conversaciones. La dirección privada del NAS solo sirve desde una red con acceso a él.
4. Pulsa **Ocultar clave**. Si la pierdes, revócala y crea otra. **Revocar** impide futuras consultas, pero no borra los datos ya guardados por el agente.

Se admiten hasta 10 claves por cuenta. Las cuentas limitadas a una lista de dispositivos no pueden crear ni usar claves de agente. Se comprueban el horario parental, la desactivación de la cuenta y las restricciones de acceso remoto en cada consulta.

## Peticiones en Seerr

El administrador puede [activar Seerr y consultar ejemplos para agentes](docs/SEERR.md). Cada usuario decide si una clave puede proponer peticiones para su revisión, enviarlas directamente o consultar en qué estado están. Las tres opciones vienen desactivadas. Las claves actuales se mantienen sin cambios. El perfil y los agentes autorizados pueden consultar cuántas películas y temporadas le quedan a la cuenta vinculada en Seerr.

## Wrapped

Un resumen anual de lo que ve y escucha cada usuario, con pantallas que se pueden compartir como imagen o con un enlace, y ver como vídeo en otras aplicaciones. Viene apagado. Cada uno lo activa en su perfil, en **Wrapped · Tu resumen del año**, y ve solo el suyo. El administrador del servidor puede ver el de quien lo tenga activado.

- **Qué se guarda:** una línea por reproducción de película, episodio o canción, con el título, los géneros, sus identificadores, la fecha, los segundos vistos de verdad, la duración, si se terminó y el nombre del dispositivo. No se guarda la IP. Las pausas y los saltos no cuentan. Tampoco se guarda lo visto menos de 60 segundos ni una canción escuchada menos de 30.
- **Dónde:** en `DataPath/personal-ai/wrapped/<id del usuario>/<año>.jsonl`, y las preferencias en `settings.json`. Nada sale del servidor, salvo lo que cada uno comparta.
- **Cuándo se ve:** el de cada año aparece cuando termina. Los anteriores están en **Años anteriores**.
- **Clasificación:** muestra las horas de vídeo de quienes lo tienen activado, sin nombres. Con menos de tres personas no sale. En un grupo pequeño, alguien podría adivinar de quién son.
- **Compartir con un enlace:** **Crear enlace**, dentro del Wrapped, da una dirección que se abre sin cuenta. Muestra las mismas pantallas, sin la clasificación ni la hora más tardía. Quien la tenga verá el nombre, los títulos y las horas vistas. Caduca a los 30 días y se puede anular antes en el perfil. También deja de funcionar al desmarcar la casilla o borrar los datos. Al volver a crearlo se actualizan las pantallas y la dirección no cambia. El administrador ve todos los enlaces y puede anularlos. Solo se guardan las imágenes y el vídeo, en `DataPath/personal-ai/wrapped/links`. Para abrirlo desde fuera de casa, Jellyfin tiene que ser accesible desde Internet.
  - Quien lo abra también puede poner la música y descargar un vídeo vertical con las pantallas. Los botones aparecen cuando el servidor termina de montarlo, normalmente en menos de un minuto. No hace falta cuenta, y el enlace no da acceso a la biblioteca. Los enlaces creados antes de la 2.1.1 no los tienen hasta que se vuelvan a crear.
- **Verlo en Moonfin y otras aplicaciones:** **Vídeo para mis apps**, dentro del Wrapped, crea un vídeo con las mismas pantallas y su música. Aparece en la pantalla de inicio como una biblioteca más, **Wrapped de** y el nombre del usuario, sin instalar nada en la aplicación. Se ha probado en la web de Jellyfin y en la de Moonfin 3.2.0. No saldrá en las aplicaciones que no muestren los canales de Jellyfin.
  - Solo aparece en la cuenta de su dueño, que necesita acceso a los canales. Si una cuenta no lo tiene, el perfil del administrador lo avisa y ofrece **Dar acceso**, que le abre solo el suyo. En el panel de control no se puede elegir, porque Jellyfin solo enseña ahí los canales del propio administrador. Por eso, si después guardas la pestaña **Acceso** de esa persona sin marcar todos los canales, lo pierde y hay que volver a dárselo. Como con cualquier vídeo de Jellyfin, podría abrirlo quien conozca su identificador interno.
  - No se actualiza solo: al volver a crearlo se sustituye el de ese año. Se quita en el perfil, al desmarcar la casilla o al borrar los datos. Verlo no cuenta en el Wrapped.
  - Lo monta el ffmpeg de Jellyfin, de uno en uno y con prioridad baja. Se guarda en `DataPath/personal-ai/wrapped/videos`. Las personas sin cuenta tienen el suyo en su enlace.
  - **Automático cada año:** la tarea programada **Crear los vídeos del Wrapped** crea el del último año terminado a quien tenga activado el Wrapped y no lo tenga. Se comprueba cada noche a las 4:00, así que los de un año llegan el 1 de enero, o la primera noche en que el servidor esté encendido. Se hace una vez por persona y año: si alguien quita el suyo, no vuelve. Usa la zona horaria del servidor; en Docker es UTC si no se indica otra con `TZ`. Se puede ejecutar, cambiar de hora o desactivar en **Panel de control → Tareas programadas → Personal AI**.
  - **Años anteriores:** en el mismo sitio, **Crear los vídeos del Wrapped de todos los años** crea los que falten de cada año terminado, también los que alguien haya quitado. No tiene horario y solo la puede ejecutar un administrador.
  - El administrador puede crear el de quien tenga activado el Wrapped: con **Vídeo para sus apps**, dentro del Wrapped de esa persona, o con **Crear el vídeo de** y el año **para los demás**, en su propio perfil, que crea los que falten. Cada vídeo aparece solo en la cuenta de su dueño, que es quien puede quitarlo.
- **Que lo envíe un agente:** al crear una clave, marca **Ver y descargar los vídeos de mi Wrapped** (`Wrapped`). Viene apagado, y las claves de antes no lo tienen. El agente obtiene solo los vídeos de la cuenta que creó la clave, también si es de un administrador. No puede crearlos ni quitarlos.
  - Es el mismo vídeo de las aplicaciones: a diferencia del enlace, muestra la clasificación y la hora más tardía. Tenlo en cuenta si el agente lo va a publicar en un grupo.
  - `GET /AI/WrappedVideos` devuelve `Enabled` y, en `Videos`, el año (`Year`), los segundos (`Seconds`), los bytes (`Size`) y la fecha de creación (`Made`) de cada uno. `GET /AI/WrappedVideos/2025` descarga el MP4 de ese año, o devuelve 404 si no está creado. Las dos usan la cabecera `X-AI-Key` y no admiten parámetros en la URL.
- **Música:** **Poner música** usa la canción más escuchada del año o, si no hay, la sintonía (`theme.mp3`) de lo más visto. Sin ninguna de las dos, el botón no aparece. En un enlace suena la misma, dentro de su vídeo.
- **Cómo se borra:** **Borrar mis datos** elimina todos los años y las filas del usuario en el archivo de importación. No se puede deshacer, y deja de apuntar hasta que se vuelva a marcar la casilla. Desmarcarla deja de apuntar y oculta el Wrapped, también al administrador, hasta que se marque de nuevo. Lo guardado se conserva. Al eliminar una cuenta de Jellyfin también se borra lo suyo. Si el plugin estaba apagado, se borra cuando la cuenta lleva 30 días sin aparecer en Jellyfin.

### Importar un historial anterior

El administrador puede dejar un archivo en `DataPath/personal-ai/wrapped/import.jsonl`, con una línea JSON por reproducción:

```json
{"User":"00000000000000000000000000000000","Id":"origen:1","Group":"origen:1","Item":null,"Type":"Movie","Title":"Ejemplo","Series":null,"SeriesItem":null,"Season":null,"Episode":null,"Year":2023,"Genres":["Drama"],"ProviderIds":{"Imdb":"tt0000000"},"Start":"2025-03-01T20:00:00Z","Seconds":4500,"Runtime":5400,"Finished":false,"Device":"TV"}
```

- `User` es el id de la cuenta de Jellyfin, no su nombre. `Id` evita importar dos veces una fila y `Group` une los trozos de una misma reproducción. Si entre todos suman menos del tiempo mínimo, no se importan.
- `Type` es `Movie`, `Episode` o `Audio`. En un episodio, `ProviderIds` son los de la serie. Una canción lleva además `Artist` y `Album`.
- `Start` necesita zona horaria. `Runtime` puede ser `null`, y entonces `Seconds` no puede pasar de cuatro horas.

**Personas sin cuenta en Jellyfin.** Sustituye `User` por `Person`, con un nombre distinto para cada una. El administrador las verá en su perfil, en **Ver el Wrapped de otra persona**, y podrá enviarles las imágenes con **Compartir** o **Compartir todas**, o una dirección con **Crear enlace**, que también lleva la música y el vídeo. No hace falta crearles una cuenta, y no entran en la clasificación. Sus datos solo están en ese archivo: para eliminarlos, quita sus líneas. Su enlace deja de funcionar entonces. Avísalas antes de usar su historial.

Cada usuario importa lo suyo al activar el Wrapped, solo de antes de ese momento. Si dejas un archivo más nuevo, reinicia Jellyfin para añadir lo que falte. Lo que alguien haya borrado no vuelve. Al arrancar, también se quitan del archivo las filas borradas y las de cuentas que llevan 30 días sin aparecer en Jellyfin. El registro indica cuántas filas se han importado, enlazado con la biblioteca y descartado, sin títulos ni nombres. Importar no cambia lo visto, las notas ni los favoritos.

El archivo contiene el historial de todos. Protégelo como el resto de los datos de Jellyfin y elimínalo cuando no lo necesites. Si lo eliminas, dejarás de ver a las personas sin cuenta.

## Buscar por título y año · Letterboxd

Desde la 2.0, `POST /AI/Match` también admite `{"Items":[{"Type":"Movie","Title":"The Godfather","Year":1972}]}`. El agente extrae el título y el año del CSV. Se compara el título completo, local u original, sin distinguir mayúsculas ni espacios repetidos. Si hay varias películas visibles del mismo año se devuelve `Ambiguous`. No se selecciona una automáticamente. Usa el `Id` verificado al enviar `/AI/Imports`.

## Importar gustos desde un agente

1. En **Perfil → Jellyfin Personal Sync & AI**, activa **Catálogo** y elige qué puede proponer el agente. Puedes autorizar notas, favoritos y vistos por separado. Estos permisos no le dan acceso de lectura al historial ni a las notas.
2. Pide al agente que convierta tu exportación de MovieLens, Trakt, AniList o MyAnimeList al formato de abajo. El agente se encarga de obtener los datos y adaptar la escala de las notas. El plugin recibe JSON y no necesita las contraseñas de esos servicios.
3. En **Importaciones e historial**, pulsa **Actualizar → Revisar**. Comprueba los títulos, las notas anteriores y nuevas y cualquier cambio en las reproducciones. Elige **Confirmar cambios** o **Rechazar**. Si quieres corregir una fila, rechaza el lote y pide otro.
4. Para revertirlo, abre **Ver cambios → Deshacer cambios**. Funciona incluso tras revocar la clave. **Borrar registro** elimina la opción de deshacer y conserva los cambios en Jellyfin.

Si no quieres confirmar cada lote, crea una clave con **Aplicar esos cambios directamente**. Viene desactivado y las claves anteriores no lo tienen. El agente solo puede cambiar lo que hayas marcado, y solo tú puedes deshacerlo, en **Importaciones e historial**. El historial guarda los últimos 30 lotes, así que un agente que envía muchos lotes pequeños deja antes sin deshacer los más antiguos.

### Formato para agentes

Usa HTTPS con `X-AI-Key` y `Content-Type: application/json`. Las dos rutas requieren `Library`. No envíes credenciales ni identificadores de usuario en el cuerpo o la URL.

- `POST /AI/Match` busca coincidencias sin modificar nada. Envía `{"Items":[{"Type":"Movie","ProviderIds":{"Imdb":"tt0133093"}}]}`. Cada resultado incluye el índice original desde cero y el estado. Las coincidencias incluyen el identificador local y el título.
- `POST /AI/Imports` propone de 1 a 200 elementos por lote. El campo opcional `Source` identifica la procedencia. Límite de 256 KiB por petición.

```json
{
  "Source": "MovieLens",
  "Items": [
    { "Type": "Movie", "ProviderIds": { "Imdb": "tt0133093" }, "Rating": 9, "Favorite": true },
    { "Type": "Series", "ProviderIds": { "Tmdb": "1396" }, "Likes": true },
    { "Type": "Episode", "ProviderIds": { "Tvdb": "349232" }, "Played": true }
  ]
}
```

| Permiso | Cambios permitidos |
| --- | --- |
| `WriteRatings` | Una opción entre `Rating` (0 a 10), `Likes` (sí equivale a 10 y no a 1) y `ClearRating: true` (quitar nota). |
| `WriteFavorites` | `Favorite` con valor verdadero o falso. |
| `WritePlayed` | `Played` para películas y episodios individuales. No marca series enteras. |
| `WriteDirectly` | Aplica al momento los cambios de los otros tres permisos. Necesita al menos uno de ellos. |

Cada fila requiere `Type` y el `Id` local de Jellyfin o uno o varios `ProviderIds` del propio elemento. Si se indican varios identificadores, todos deben coincidir. Para un episodio usa su identificador de episodio. Un ID de MovieLens necesita convertirse primero a uno compatible, por ejemplo IMDb. Si una película tiene 4,5 sobre 5, envía 9 sobre 10. Evita inferir vistos o favoritos a partir de una nota.

Los campos omitidos se conservan. Cambiar a visto borra el punto de reanudación, asegura al menos una reproducción y conserva la fecha disponible. Cambiar a no visto borra el avance, la fecha y el contador. Una nota por sí sola no altera estos datos.

El agente recibe `Matched`, `Skipped`, `Items` y, si hay coincidencias únicas, un `Id` de propuesta. `Unmatched`, `Ambiguous` y `Duplicate` se omiten. Dos versiones de una película en bibliotecas distintas cuentan como una al marcarla como vista o no vista: se usa la principal, y la otra sale como `Duplicate`. `Status` indica cómo queda el lote: `Pending` si espera la confirmación, `Applied` si se ha aplicado y `Applying` si se interrumpió a medias. Con `WriteDirectly`, un lote que no se puede aplicar queda en `Pending` y uno interrumpido se deshace desde el perfil. No lo envíes otra vez, avisa al usuario. Solo la sesión de la cuenta puede revisar, confirmar, rechazar o deshacer. Si falta un permiso se rechaza toda la petición (403). Una propuesta con datos inválidos devuelve 400. Al alcanzar diez propuestas abiertas se devuelve 429.

### Historial y seguridad

Las propuestas pendientes caducan a los siete días y se retiran al revocar la clave. El historial conserva hasta 30 lotes terminados por cuenta, ordenados por fecha de revisión. Protege `DataPath/personal-ai/imports` y sus copias de seguridad. Allí se guardan referencias a títulos, la procedencia y los valores necesarios para revisar o deshacer las operaciones.

Antes de confirmar se revisan de nuevo el acceso, la identidad de cada título y los campos que van a cambiar. Si algo ha cambiado (409), no se aplica nada: rechaza la propuesta y pide otra. Al deshacer, los títulos eliminados o modificados después se dejan como están y se deshace el resto. Si ya no queda nada que deshacer, se devuelve 409. Jellyfin escribe por título. Si se interrumpe el proceso, abre el registro y usa **Deshacer cambios** para recuperar los elementos afectados. Si en ese momento no tienes acceso a algún título, sigue en el historial para deshacerlo más adelante. Los cambios posteriores en otros campos se conservan.

## Consultas de lectura

Todas usan `GET` y la cabecera `X-AI-Key`. La identidad se resuelve en el servidor. No se admite un identificador de usuario en las consultas. Los agentes necesitan admitir peticiones HTTP con cabeceras personalizadas.

| Ruta | Respuesta |
| --- | --- |
| `/AI/Context` | Secciones autorizadas. Agrupa los episodios por serie en historial, favoritos y progreso de cada página. Conserva cada novedad, siguiente episodio y valoración por separado. |
| `/AI/History` | Películas y episodios marcados como vistos, fecha de última reproducción y contador `PlayCount`. |
| `/AI/Progress` | Contenido en curso y porcentaje visto. Con historial también incluye `LastPlayed` y `DaysSinceLastPlayed` cuando se conoce la fecha. |
| `/AI/NextUp` | Siguiente episodio según Jellyfin, con serie, temporada y número. Requiere historial y progreso. |
| `/AI/Favorites` | Películas, episodios y series favoritos. |
| `/AI/Library` | Películas y series accesibles con `DateAdded`, sin el estado de reproducción. |
| `/AI/RecentlyAdded` | Películas y episodios por fecha de incorporación, del más reciente al más antiguo. Requiere catálogo. |
| `/AI/Ratings` | Películas, series y episodios con nota personal, incluso si figuran como no vistos. Requiere el permiso independiente `AllRatings`. |
| `/AI/Profile` | Géneros por número y porcentaje de títulos distintos de la página de historial, favoritos y progreso autorizados. |
| `/AI/Stats` | Totales de películas y episodios vistos. Si también se autoriza el historial, incluye `MostPlayed`. |

### Cómo interpretar los datos

Las mismas reglas se aplican al resumen de `/AI/Context`.

- **Continuar viendo**. `DaysSinceLastPlayed` cuenta días completos desde la última reproducción. Una pausa larga por sí sola no demuestra abandono. `NextUp` usa la selección de Jellyfin, incluidos episodios que se pueden reanudar.
- **Novedades**. `DateAdded` corresponde a `DateCreated` en Jellyfin. Según el servidor puede ser la fecha de creación del archivo. No indica el estreno.
- **Identificadores**. Cuando existen, `ProviderIds` identifica el elemento y `SeriesProviderIds` identifica la serie accesible de un episodio. En un resumen de serie, `ProviderIds` corresponde a la serie. Se admiten TMDb, IMDb, TVDb, AniDB, AniList y MyAnimeList (`Mal`). Los campos `Id` y `SeriesId` son locales.
- **Lista completa de valoraciones** (`AllRatings`) se puede autorizar por sí sola. La sección `Ratings` devuelve notas y votos, sin historial, favoritos ni progreso. Por ejemplo, un agente puede detectar un voto negativo de una película marcada como no vista. La lista se limita a bibliotecas accesibles y no modifica el resumen de géneros.

- **Historial** incluye `PlayCount`. Jellyfin puede incrementarlo al iniciar una reproducción. Un valor de tres no garantiza tres visionados completos ni una valoración positiva. En el resumen de una serie se suman los contadores de los episodios distintos de la página.
- **Historial y contenido en curso** añaden `SeriesProgress` a los episodios y a sus series agrupadas. Los campos `WatchedEpisodes`, `TotalEpisodes`, `Percent` y `Completed` usan el recuento de Jellyfin para esa cuenta, independientemente de la página. Completa significa que ha visto todos los episodios disponibles en el servidor. La serie puede seguir en emisión.
- **Historial y estadísticas** incluyen en `Stats.MostPlayed` hasta diez películas o episodios marcados como vistos, ordenados por contador en todas las bibliotecas accesibles. Cada episodio ocupa su propia posición. Estadísticas por sí solas solo devuelve totales.
- **Valoraciones** (`Ratings`) requiere al menos historial, favoritos o contenido en curso. Añade `Rating` (0 a 10) y `Likes` a los elementos de esas secciones que tengan valoración. Jellyfin deriva `Likes` de la nota (al menos 6,5). Un campo ausente indica información desconocida o no compartida. Nunca lo interpretes como un voto negativo. El catálogo no muestra valoraciones.
- **Episodios y series** se valoran por separado. Los episodios pueden incluir `SeriesRating` y `SeriesLikes` de la serie visible. En el resumen agrupado, `Rating` y `Likes` corresponden a la serie. `AverageEpisodeRating` y `RatedEpisodes` describen solo los episodios valorados de la página.
- **Géneros** incluye `Titles` y `SharePercent` por género. Un título puede pertenecer a varios géneros. Con valoraciones disponibles se añaden `RatedTitles`, `AverageRating`, `LikedTitles` y `DislikedTitles`. Cada película o serie cuenta una vez y las notas de episodios no se convierten en votos de serie.

La paginación admite `?startIndex=0&limit=100` con un máximo de 200 elementos por sección. El total se refiere a elementos antes de agrupar. El resumen de géneros describe la página consultada. Los totales de estadísticas son globales para las bibliotecas accesibles. Se devuelve HTTP 401 para claves inválidas o inactivas y 403 si la clave no permite consultar la sección.

## Mantenimiento

Si no aparece la sección, recarga sin caché y comprueba que ambos plugins están activos. No se requiere editar el cliente ni abrir puertos adicionales.

El servidor guarda identificadores, permisos, fechas y resúmenes SHA-256 de secretos aleatorios de 256 bits en `DataPath/personal-ai/keys.json`. Excluye la cabecera privada de los registros del proxy. Al restaurar una copia de ese archivo pueden reactivarse claves revocadas después de la copia.

Para retirar la integración, desactiva Personal AI y reinicia. Si retiras el archivo de claves con el servidor detenido, ninguna clave anterior funcionará al reinstalar.

## Compilación

Ejecuta estos comandos con el SDK .NET 10 desde la raíz del proyecto.

```powershell
dotnet build src/Jellyfin.Plugin.PersonalAI.csproj -c Release -v q /clp:ErrorsOnly
dotnet build tests/Tests.csproj -v q /clp:ErrorsOnly
dotnet tests/bin/Debug/net10.0/Tests.dll
dotnet build tests/Engine/Engine.csproj -v q /clp:ErrorsOnly
dotnet tests/Engine/bin/Debug/net10.0/Engine.dll
node --check src/Web/profile.js
node --check src/Web/wrapped.js
node --check src/Web/shared.js
```

`Engine.dll` acepta los nombres de sus partes, como `Engine.dll titles edges`, para ejecutar varias a la vez.

La prueba opcional `python -I tests/isolated_server.py` requiere una instancia desechable y vacía de Jellyfin 12.4 en el puerto de bucle local 19546 con ambos plugins cargados, la carpeta local `.work/` y vídeos ficticios de diez minutos en `/media/Visible/Example (2023).mp4`, `/media/Private/Secret (2024).mp4` y `/media/Series/Serie IA (2025)/Season 01/Serie IA S01E01.mp4` y `S01E02`. Usa un archivo `tvshow.nfo` con el género Drama para la serie. Añade también una canción de tres minutos en `/media/Music/`. Crea usuarios y bibliotecas de prueba. Nunca debe apuntar a un servidor real.

Para probar la interfaz de forma aislada, ejecuta `node tests/profile.cjs`, `node tests/setup.cjs` y `node tests/wrapped.cjs` con `jsdom` disponible en `NODE_PATH`. La prueba de importación por ID externo usa el identificador TMDb de la película de prueba cuando existe en su NFO.

## Publicar una actualización

Incrementa la versión de cuatro componentes en el proyecto y en `meta.json`. No cambies su campo `name` ni `Name` en `src/Plugin.cs`: Jellyfin retira la versión anterior por ese nombre y, con otro, mantiene las dos. Ejecuta `./package.ps1 -Changelog "Cambios de la versión"` con PowerShell 7.5 o superior. El script compila, prueba y crea el ZIP y el manifiesto actualizado. Publica el ZIP sin modificar en la release de GitHub con la etiqueta indicada. Comprueba la descarga antes de subir `manifest.json` a la rama `main`. Conserva las versiones anteriores para clientes compatibles.
