# Peticiones de películas y series en Seerr

Disponible desde la versión 2.0 de Jellyfin Personal Sync & AI. Se verificaron la identidad y las cuotas con Jellyfin 12.4 y Seerr 3.5.2 en una red aislada. Para la búsqueda y la entrega de peticiones se usó un simulador HTTPS. Queda por probar el envío completo en una instalación con catálogo y servicios de descarga.

## Para el administrador

1. Usa Seerr 3.3.0 o posterior. Las versiones anteriores no tienen la búsqueda de cuentas por el identificador de Jellyfin, y todas parecen sin vincular (`NotLinked`). En los ajustes de red de Seerr, deja desactivada la protección CSRF. Con ella, Seerr rechaza con un 403 las peticiones de cualquier programa externo y la propuesta se cierra como `SeerrDenied`. Vincula Seerr con el mismo servidor de Jellyfin. Importa los usuarios que podrán hacer peticiones o deja que entren primero en Seerr con su cuenta de Jellyfin. Revisa sus permisos de petición, límites y aprobación automática en Seerr.
2. Configura estas variables de entorno en el contenedor de **Jellyfin**. Usa la URL base de Seerr, con su subruta si la tiene, sin añadir `/api/v1`. Usa un secreto privado para el valor de la clave de servidor de Seerr. El ejemplo de Compose lee ese valor de la variable `SEERR_API_KEY` del administrador.

```yaml
environment:
  JELLYFIN_PERSONAL_SEERR_URL: "https://seerr.example.org"
  PERSONAL_SEERR_KEY: "${SEERR_API_KEY}"
```

   La clave se llama `PERSONAL_SEERR_KEY`, sin el prefijo `JELLYFIN_`, porque Jellyfin escribe en su registro el valor de las variables que empiezan así. Si usaste `JELLYFIN_PERSONAL_SEERR_KEY` en una compilación anterior, cambia el nombre, genera otra clave en Seerr y borra los registros antiguos. El nombre anterior sigue funcionando, con un aviso en el registro.

3. Aplica la configuración al recrear el contenedor de Jellyfin. Si falta la URL o la clave, las opciones se ocultan y no se pueden conceder permisos nuevos para Seerr. El certificado HTTPS debe ser de confianza. Solo si administras una red privada aislada y aceptas enviar la clave en claro, puedes habilitar HTTP con `JELLYFIN_PERSONAL_SEERR_ALLOW_HTTP=true`. No lo uses a través de Internet.
4. Si hay un proxy, debe conservar `X-Api-Key` y `X-Api-User` en todas las rutas de Seerr. No registres esas cabeceras ni `X-AI-Key`. La clave de servidor de Seerr da acceso administrativo. Restringe el acceso al entorno y a las copias de seguridad.

El plugin busca la cuenta por el identificador de Jellyfin en [la API de Seerr](https://github.com/seerr-team/seerr/blob/main/seerr-api.yml), mediante `GET /user/jellyfin/{id}`. Después utiliza [la cabecera de usuario de Seerr](https://github.com/seerr-team/seerr/blob/main/server/middleware/auth.ts) y comprueba la identidad en `/auth/me`. Si la cuenta no está vinculada o la identidad no coincide, se bloquea el envío. El agente no puede indicar el usuario de destino. No requiere Moonfin ni usa su sesión. La configuración, las propuestas y las peticiones quedan en esta instancia de Jellyfin.

## Para el usuario

En Jellyfin Web, abre **Perfil → Jellyfin Personal Sync & AI** y crea una clave para cada agente. Las claves anteriores conservan sus permisos. Puedes combinar los siguientes permisos independientemente del acceso al historial y al catálogo completo.

| Permiso | Qué autoriza |
| --- | --- |
| `ProposeRequests` | Buscar y dejar una propuesta en tu perfil. Solo tu sesión de Jellyfin puede confirmarla o rechazarla. |
| `SendRequests` | Buscar y pedir directamente en tu nombre. Puede gastar cuota e iniciar una descarga si Seerr la aprueba automáticamente. |
| `TrackRequests` | Consultar el estado de tus peticiones hechas desde este plugin, también las de otros agentes. Por sí solo no permite buscar ni pedir. |
| `Availability` | Consultar un título por identificador y ver en qué servidores autorizados está disponible. Funciona incluso sin Seerr y por sí solo no permite pedir contenido. |

Comparte solo la conexión generada con el agente por privado. Para probar, concede únicamente **Proponer peticiones**. En **Peticiones de películas y series**, comprueba el título, año, temporadas, agente y enlace a TMDB antes de pulsar **Enviar a Seerr**. Revocar una clave invalida sus propuestas pendientes. Las peticiones que ya llegaron a Seerr se gestionan allí.

### Antes de pedir una copia

Si tu agente opera en A y quieres consultar también B y C, abre **Permisos del vínculo** en A y B y activa **Permitir consultas de disponibilidad por este vínculo** en ambos. Repite en B y C. A debe poder recibir la categoría y C debe poder enviarla. En B permite reenviar actividad de otros Jellyfin hacia A y en C permite que B la siga reenviando. B puede consultar C aunque no tenga la película. En un Jellyfin sin plugin, autoriza la consulta en la conexión de Conexión rápida.

Al proponer o enviar un título identificado, el plugin comprueba el catálogo local y las rutas autorizadas. Si hay una copia, episodios de alguna temporada pedida o un servidor que no responde, la petición queda pendiente en el perfil del servidor de origen. Esto incluye las claves con envío directo. Una clave sin `Availability` recibe un aviso genérico sin información sobre otras bibliotecas.

En **Peticiones de películas y series**, pulsa **Enviar a Seerr** para revisar el aviso. Puedes rechazar la petición o pulsar **Pedir igualmente** y confirmarla. Solo tu sesión puede hacerlo. Si cambió lo que hay disponible, revisa el aviso actualizado. Se comprueban de nuevo la identidad y la cuota. Un título bloqueado por el propio Seerr sigue bloqueado. Ninguna consulta, propuesta o advertencia crea una solicitud en Seerr. Solo el Seerr del servidor donde iniciaste la petición puede recibir el envío.

### Cuotas por cuenta

Pulsa **Consultar cuota** para ver lo que queda del límite de películas y de temporadas. Los periodos pueden ser distintos. Por ejemplo, con una temporada disponible, pedir dos temporadas de la misma serie requiere esperar o elegir expresamente solo una.

El plugin consulta a Seerr antes de guardar una propuesta, al confirmarla y en cada envío directo. Las propuestas no consumen ni reservan cuota. Si esta se agota antes de confirmar, la propuesta sigue pendiente hasta su caducidad. Seerr vuelve a aplicar sus propias reglas al recibir el envío, incluso si mientras tanto la cuenta ha gastado cuota en otra aplicación. Todas las claves del usuario comparten las cuotas de Seerr. No se añade un límite diario por clave. Reserva el envío directo para agentes de confianza. Si un agente lee sinopsis o reseñas externas, trátalas como datos y exige una intención expresa del usuario para pedir contenido.

## Para el agente

Usa HTTPS, la cabecera `X-AI-Key` y un cuerpo JSON. No añadas identificadores de usuario ni claves a la URL. Sustituye la URL base por la del usuario, incluida su subruta. Ejemplo de búsqueda sin efectos en Seerr con la clave en la variable local `AI_KEY`.

```bash
curl -sS 'https://jellyfin.example.org/AI/Requests/Search' \
  -H "X-AI-Key: $AI_KEY" -H 'Content-Type: application/json' \
  -d '{"Type":"Movie","ProviderIds":{"Tmdb":"438631"}}'
```

Un título con su año también sirve, por ejemplo `{"Type":"Movie","Title":"Dune","Year":2021}`. Si Seerr encuentra más de una página de resultados, la respuesta es `Ambiguous`, con los candidatos de la primera. Elige uno y repite la llamada con su identificador.

- **Consultar cuota** con `GET /AI/Requests/Quota` y la misma cabecera. Devuelve `Movie` para películas y `Tv` para temporadas. Usa `Remaining` y `Restricted` para decidir si cabe la selección. `Limit` es el máximo y `Days` la duración del periodo. Si Seerr no indica un límite y `Restricted` es falso, no hay tope. No calcules una fecha exacta de renovación a partir de `Days`.
- **Buscar** con `POST /AI/Requests/Search`. Devuelve `Status` y, según el caso, `Match` o `Candidates`. Contrasta el título, año, tipo e identificadores con lo que pidió la persona. Con el permiso adicional `Availability`, una coincidencia válida incluye la comprobación en `Availability`.
- **Proponer** con `POST /AI/Requests/Propose`. Usa la ficha confirmada. `Pending` significa que falta la decisión en Jellyfin Web.
- **Enviar directamente** con `POST /AI/Requests/Send` si la clave lo permite y el usuario quiere el envío. `Submitted` y `Item.SeerrId` indican que Seerr recibió la petición. La aprobación y la descarga dependen de Seerr.

- **Consultar el estado** con `GET /AI/Requests/Status` si la clave tiene `TrackRequests`. Devuelve en `Items` las peticiones que guarda el plugin, con su `Status`. No incluye las que hiciste en Seerr o en otra aplicación.

| Estado | Significado |
| --- | --- |
| `Pending` | Espera tu decisión en el perfil. Seerr aún no la tiene. |
| `AwaitingApproval` | Seerr la tiene y falta que un administrador la apruebe. |
| `Approved` | Aprobada. |
| `Declined` | Denegada por un administrador de Seerr. Seerr no guarda el motivo. |
| `Failed` | Aprobada, pero Seerr no pudo pasarla a Radarr o Sonarr. |
| `Completed` | Seerr la da por terminada. |
| `Deleted` | Ya no está en Seerr. |
| `Submitted` | Enviada, sin estado conocido. Ocurre si no está entre tus últimas 100 peticiones de Seerr o si cambió la cuenta o el servidor de Seerr. |

Los demás estados, como `Rejected`, `Expired` o `Uncertain`, son los del perfil y no han cambiado.

Buscar, proponer y enviar aceptan el mismo formato. Usa **un** objeto por llamada. Para series indica las temporadas concretas al proponer o enviar.

```json
{"Type":"Movie","Url":"https://www.imdb.com/title/tt1160419/"}
```
```json
{"Type":"Movie","Url":"https://www.themoviedb.org/movie/438631-dune","Year":2021}
```
```json
{"Type":"Series","Url":"https://thetvdb.com/dereferrer/series/81189","Seasons":[1]}
```
```json
{"Type":"Series","ProviderIds":{"Tmdb":"1396","Tvdb":"81189"},"Seasons":[2,3]}
```

Se interpretan localmente los enlaces oficiales a fichas de IMDb, TMDB y TVDB. En TVDB el identificador solo aparece en los enlaces con `dereferrer` o con `?tab=series&id=`. En los demás, el último tramo es un nombre aunque sea un número, y se devuelve `ChooseMatch`. Seerr no busca películas por su identificador de TVDB. Si solo tienes ese, añade `Title` y, si lo conoces, `Year`. Los identificadores de `ProviderIds` son cadenas. Si incluyes varios, deben coincidir con la ficha. Para buscar por nombre se compara el título completo, local u original, sin distinguir mayúsculas ni espacios repetidos. Si hay más páginas, elige la ficha explícitamente. Un enlace de TVDB que solo contiene un nombre sirve como pista de búsqueda.

| Resultado | Acción |
| --- | --- |
| `Matched` | Verifica `Match.Url` y usa el identificador TMDB de esa ficha. |
| `Ambiguous`, `ChooseMatch`, `Mismatch`, `NotFound` | Comprueba los candidatos con la persona. Solicita un enlace o un año si hay dudas. No elijas el primer resultado automáticamente. |
| `ChooseSeasons`, `InvalidSeasons` | Revisa `Match.Seasons` y pide temporadas concretas. Se excluyen especiales y temporadas sin episodios. |
| `Unavailable`, `Duplicate` | La selección ya está disponible, bloqueada, en trámite o coincide con otra petición. Una temporada nueva se puede pedir aunque Seerr dé la serie por disponible. Revisa Seerr antes de cambiar la selección. |
| `AvailableHere`, `AvailableElsewhere`, `AvailabilityUnknown` | Revisa `Availability.Servers` y explica al usuario qué copias se han encontrado o qué servidor no respondió. Si hay una petición pendiente, solo su perfil puede autorizarla. |
| `Uncertain` | Se perdió la confirmación o la respuesta no acredita todas las temporadas. No repitas el envío. El usuario debe revisar Seerr y archivar el aviso en su perfil. |
| `SeerrError` | Seerr no respondió, o respondió algo que no se entiende. También ocurre con un identificador de TMDB que no existe. Comprueba el identificador antes de repetir. |
| `SeerrRejected` | Seerr no admite la petición tal como está. No la repitas sin cambios. |
| `InvalidInput`, `ProviderIdRequired` | Corrige el cuerpo de la llamada. El segundo indica que falta un identificador. |
| `AvailabilityChanged` | Los vínculos o sus permisos cambiaron durante la consulta. Repítela. |
| `Disabled`, `NotLinked`, `IdentityMismatch` | Revisa la configuración, la versión de Seerr y la vinculación de la cuenta en él. |
| `Forbidden`, `Revoked`, `SeerrDenied` | Revisa los permisos de la clave, los de Seerr y la cuota. |
| `QuotaExceeded` | `Required` indica el coste de la selección y `Quota` contiene los límites actuales. Si se agota la cuota entre la validación y el envío de una propuesta, esta sigue pendiente. Cuando se recupere la cuota, el titular debe volver a confirmarla. No hay reenvío automático. Consulta al usuario antes de reducir la selección. |
| `Busy`, `RateLimited`, `ReviewRequired` | Espera o pide al usuario que revise las peticiones pendientes. Si Seerr limita el envío de una propuesta ya confirmada, sigue pendiente y el titular puede confirmarla más tarde. |

Los fallos de permisos, vinculación o conexión pueden devolver HTTP 4xx o 5xx. Comprueba también `Status` cuando recibas HTTP 200. Seerr determina si la solicitud está permitida y puede ir por detrás del catálogo. La comprobación adicional lee los catálogos de Jellyfin autorizados en ese momento. Se solicitan versiones estándar. No se envían automáticamente todas las temporadas ni se recorta una selección con temporadas ya disponibles.

### Consultar sin crear peticiones

Usa `POST /AI/Availability` con `X-AI-Key`. Acepta una referencia inequívoca de IMDb, TMDB o TVDB en `ProviderIds` o una URL con identificador. Envía todos los identificadores que conozcas: un servidor que solo tenga guardado el de TMDB no reconoce el título por el de TVDB y responde `NotFound`. Un nombre o un enlace sin identificador devuelve `ProviderIdRequired`. Si solo tienes un título, resuélvelo antes mediante la búsqueda de Seerr cuando tengas permiso.

```json
{"Type":"Movie","ProviderIds":{"Tmdb":"157336"}}
```

```json
{"Type":"Series","ProviderIds":{"Tvdb":"121361"},"Seasons":[1,2]}
```

La respuesta tiene un estado general y una fila por servidor consultado. En este ejemplo solo C tiene una copia visible.

```json
{
  "Status": "AvailableElsewhere",
  "Servers": [
    {"Server":"A","Local":true,"Status":"NotFound"},
    {"Server":"B","Local":false,"Status":"NotFound"},
    {"Server":"C","Local":false,"Status":"Available","Qualities":["4K HDR"]}
  ]
}
```

- `AvailableHere` indica una copia local. `AvailableElsewhere` indica una copia en otro servidor. Comunica las opciones antes de proponer otra descarga. Si se trata de una serie, `EpisodesAvailable` detalla los episodios reales en `Seasons`, por ejemplo `[{"Season":1,"Episodes":[1,2,4]}]`. Si tu cuenta no puede usar sus vínculos, por ejemplo porque no tiene acceso remoto, esos servidores figuran como desconocidos. No presupongas que una temporada está completa. No aparecen los archivos sin número de temporada o de episodio, ni los de duración desconocida. Si no queda ningún otro, la fila es `Unknown`. Si omites `Seasons` en la consulta, se buscan todas las temporadas numeradas.
- `AvailabilityUnknown` indica que no se ha encontrado una copia y hay respuestas desconocidas. Revisa las filas `Unknown` también cuando haya alguna copia. `NotFound` solo se refiere a los catálogos visibles que se han podido consultar. Si una copia coincide en un identificador y difiere en otro, por ejemplo porque sus metadatos están anticuados, la fila es `Unknown`. Si no se puede leer el archivo de sincronización de la cuenta, se añade una fila `Unknown` terminada en `(vínculos)`, porque no se ha podido consultar a los servidores vinculados. Los vínculos sin autorización se omiten.
- `Qualities` incluye únicamente calidades deducibles de los metadatos de vídeo. Si un título tiene varias versiones, aparecen las de todas las que puede ver la cuenta. Una lista vacía significa que la calidad no está identificada. La disponibilidad describe lo que figura en el catálogo, sin abrir el archivo ni iniciar una reproducción.
- La consulta permite una ráfaga de doce comprobaciones por cuenta y recupera una por segundo. Ante HTTP 429, espera antes de consultar otra vez. Una comprobación de disponibilidad también puede formar parte de una búsqueda o una petición.
- Si `Propose` o `Send` devuelve un aviso con `Item.Status = Pending`, indica al usuario que revise la petición en su perfil. Si recibes `ReviewRequired` sin detalles, remite al usuario al mismo apartado. No repitas el envío, no reduzcas las temporadas por tu cuenta y no interpretes una propuesta como una solicitud enviada.

## Revisión y conservación

Solo la sesión del titular puede consultar `GET /AI/Requests` o usar `POST /AI/Requests/{id}/Confirm`, `POST /AI/Requests/{id}/ConfirmAnyway`, `POST /AI/Requests/{id}/Reject` y `POST /AI/Requests/Hide`. Si al confirmar aparece un aviso, el perfil devuelve el valor `Review` de esa comprobación en la segunda confirmación. Se vuelven a comprobar la identidad, la ficha, la disponibilidad y la clave antes del envío. Confirmar no admite cambios de título ni de cuenta.

Se guardan hasta diez propuestas o envíos sin confirmar y los últimos treinta resultados por usuario en `DataPath/personal-ai/requests`. Las propuestas caducan a los siete días. En **Historial** puedes ocultar las que ya se enviaron, rechazaste o caducaron, una a una o todas a la vez. Pasan a **Ocultas**, desde donde puedes volver a mostrarlas. Ocultar no cancela nada en Seerr ni permite pedir lo mismo dos veces por error. Una petición pendiente hay que enviarla o rechazarla antes. Un envío sin respuesta se conserva hasta que el usuario compruebe el resultado y lo archive. Para detectar coincidencias se usan el tipo, el identificador TMDB y las temporadas en común. La protección local frente a duplicados complementa el control de Seerr.

## Comprobación manual sin solicitar contenido

1. En un entorno de prueba, vincula una cuenta normal de Jellyfin a Seerr. Configura dos películas cada siete días y una temporada cada treinta días, sin solicitudes previas.
2. Desde el perfil pulsa **Consultar cuota**. Deberías ver dos películas y una temporada disponibles. Comprueba los mismos valores con una clave que solo permita proponer.

```bash
curl -sS 'https://jellyfin.example.org/AI/Requests/Quota' -H "X-AI-Key: $AI_KEY"
```

3. Prueba la consulta con una clave que solo tenga Catálogo. Debe devolver HTTP 403. La consulta de cuota nunca acepta un identificador de usuario.
4. Para probar confirmaciones, accesos cruzados, caducidad, cortes y solicitudes parciales sin consumir cuota de nadie, sigue las [instrucciones del laboratorio aislado](LOCAL-SYNC.md#pruebas).
