# Jellyfin Personal Sync & AI · rama de desarrollo

La función viene desactivada. No se ha cambiado el número del plugin, el manifiesto ni el catálogo publicado. Las pruebas usan Jellyfin 12.4, cuentas ficticias y una copia local del plugin. No instales esta compilación en producción. Actualiza todos los pares del laboratorio a la misma revisión. Los prototipos anteriores no reconocen la nueva aprobación ni las marcas de entrega. Crea nuevas invitaciones y revisa los permisos de envío de cada proveedor después del cambio.

## Configuración de laboratorio

En cada instancia guarda `sync.json` dentro de `DataPath/personal-ai`. Los administradores deben acordar los nombres y autorizar explícitamente al otro servidor. Usa identificadores ASCII de hasta 64 caracteres, sin comas ni espacios en los extremos. Solo se admiten URL HTTPS con certificado válido. Configura un secreto diferente por pareja de servidores, generado a partir de 32 bytes aleatorios codificados en base64 o base64url. Guárdalo fuera del repositorio y restringe los permisos del archivo y las copias de seguridad. La cuenta de usuario no recibe ese secreto. Si el archivo no se puede leer o contiene un valor no válido, la sincronización queda desactivada y el registro de Jellyfin muestra un error. Mientras tanto, las peticiones a Seerr de las cuentas con vínculos requieren revisión. Corrige el archivo y reinicia Jellyfin.

```json
{
  "Enabled": true,
  "Name": "A",
  "Peers": [
    { "Name": "B", "Url": "https://b.example.test/jellyfin/", "Secret": "<secreto compartido de A y B>" }
  ]
}
```

B declara A con la URL de A y la misma credencial del par A–B. Para comunicar B y C, añade otra entrada en B y la correspondiente en C con otro secreto. A y C no necesitan una relación directa. El servicio lee la configuración al iniciar. Una cuenta deshabilitada, fuera del horario permitido, sin acceso remoto o con una lista restringida de dispositivos no participa.

## Cifrado por tramo

En A ↔ B ↔ C, B descifra los mensajes de A y cifra los de C con una clave distinta. B puede leer los identificadores y avances que retransmite incluso si carece de la película. Vincula únicamente servidores de confianza. Un proxy HTTPS ve la ruta, los identificadores de servidor y sesión, los tamaños y los tiempos. El cuerpo de las peticiones y respuestas de sincronización queda protegido hasta el plugin del siguiente servidor. Este cambio cubre el transporte entre plugins. Los archivos locales siguen requiriendo protección del sistema y del administrador.

El receptor entrega un identificador de sesión público mediante HTTP 428 al empezar, al reiniciar o al rotar la sesión. El cliente repite la solicitud una vez con la nueva sesión. Las claves de AES-256-GCM se derivan con HKDF-SHA256 de la clave del par, la sesión, los servidores, el sentido, la operación y el tipo de mensaje. Cada petición autenticada se acepta una vez por sesión. La respuesta se asocia a la petición concreta. La sesión se renueva tras cinco minutos o 8192 peticiones aceptadas. Los datos se comprimen con Brotli antes de cifrarlos. El límite de datos comprimidos es 8 MiB, y un mensaje admite hasta 30.000 eventos. Cuentan también los que un servidor retransmite de otros, y cada cuenta aporta los suyos. Si se supera, el perfil muestra **Sin sincronizar** con el nombre del servidor y el motivo, y no se recibe nada por ese vínculo. Para reducirlos, usa **Solo desde ahora**, limita las categorías o excluye bibliotecas. Si usas un proxy, permite hasta 12 MiB para el cuerpo codificado.

**Migración desde el prototipo anterior.** Detén la sincronización de ambos extremos, actualiza ambos plugins y reemplaza la clave de cada pareja por una nueva. El prototipo anterior enviaba la clave en una cabecera HTTPS. La compilación nueva rechaza esa cabecera y los mensajes sin cifrar. Conserva los nombres de los pares, los archivos de cuentas y los vínculos existentes. Si una clave no alcanza 32 bytes al decodificarla o se reutiliza para dos vecinos de un mismo servidor, la sincronización de esa instancia queda desactivada.

## Vinculación

1. En el perfil web de A, abre **Jellyfin Personal Sync & AI → Sincronización entre cuentas**, elige B y selecciona **Solo desde ahora** o **Combinar el historial existente**. En **Combinar el historial existente**, el consentimiento incluye el historial que llegue después desde otras cuentas vinculadas, según los permisos de cada tramo. Por ejemplo, si B se vincula más adelante con C, A podrá recibir el historial de C a través de B. Lo que los permisos dejaron fuera de la vista previa no se añade si los amplías después: desde entonces solo se comparte la actividad nueva. Para incluir ese historial, desvincula y vuelve a vincular con los permisos nuevos. Los borrados previos quedan excluidos. Pulsa **Crear invitación** y guárdala en privado.
2. En B, selecciona A, elige el mismo modo, pega el código de un solo uso y pulsa **Canjear invitación**. Caduca en diez minutos. A recibe el nombre de usuario de B. El canje por sí solo no entrega el historial.
3. En A, pulsa **Actualizar conexiones**, comprueba el nombre y el servidor y pulsa **Reconozco esta cuenta**. Si no es la tuya, pulsa **Rechazar cuenta**. Esto requiere que confíes en cómo el administrador de B identifica a sus usuarios.
4. Vuelve a B y pulsa **Vista previa**. La comparación comparte identificadores y posiciones con las cuentas autorizadas. Revisa los cambios previstos en cada destino y pulsa **Confirmar y vincular** o **Cancelar**. Una vista parcial informa de las sedes ausentes y permite volver a intentarlo. Si cierras el perfil, vuelve a **Vista previa** para recuperar el borrador antes de que caduque. Puedes cancelarlo. Si ha cambiado el plan, cancela y crea otra invitación. Para activar el vínculo hace falta revisar el conjunto completo. Repite desde B hacia C para enlazar tu tercera cuenta.
5. **Sincronizar ahora** anticipa la consulta periódica de 30 segundos. Cada usuario dispone de una ráfaga de cuatro consultas y recupera una cada tres segundos. Si se alcanza el límite, el servidor devuelve HTTP 429. **Desvincular** corta la ruta sin borrar lo ya aplicado.

## Comportamiento y límites de esta prueba

- Cada origen conserva los últimos cambios en `DataPath/personal-ai/sync`. Los enlaces usan credenciales propias. Las claves de IA no autorizan la vinculación ni la sincronización. Trata los archivos de sincronización y sus copias como privados.
- Los vecinos consultan los orígenes conectados, conservando el identificador de cada cambio y su orden causal. El intermediario puede conocer los identificadores y avances aunque no tenga la película. No se transfieren archivos multimedia ni contraseñas de Jellyfin.
- Solo se aplican coincidencias visibles y únicas con identificadores compatibles. La tolerancia de duración es el menor valor entre el 0,5 % y 60 segundos. La identificación de ediciones es conservadora y limitada a etiquetas reconocidas. Los capítulos requieren identificador propio o identificación de serie y numeración coincidente.
- Se preservan notas, favoritos y contadores de reproducción. Repetir un título conserva su marca de visto. Las importaciones y las escrituras aplicadas por el plugin no generan actividad nueva. Al combinar el historial se incluyen los títulos ya importados, que no se envían a servicios externos.
- Un título que aparece después de vincular puede traer un estado anterior, que no se comparte como actividad nueva. Si otra aplicación edita sus datos por la API de Jellyfin, solo cuenta como actividad cuando la última reproducción es de las últimas 24 horas o no tiene fecha.
- Jellyfin guarda la ficha completa de cada título al marcar un favorito, poner una nota o cambiar el progreso. El plugin lee cada ficha justo antes de escribirla. Si dos cambios del mismo título coinciden en ese instante, puede quedar solo uno de ellos.
- Para un mismo título se comparan los relojes vectoriales. Si un cambio incluye todos los contadores anteriores y avanza alguno, gana aunque sea un rebobinado. Si son independientes, o hay dos eventos distintos con el mismo reloj, el perfil pide elegir, salvo que todos dejen el título en el mismo estado, por ejemplo visto en ambos servidores. La elección incorpora ambos relojes y, si el vínculo combina el historial, también llega al otro servidor cuando se refiere a actividad anterior. Si el título ya estaba visto o a medias antes de vincularte, **Conservar en este servidor** mantiene ese estado sin publicar el historial previo. Si cambia el progreso durante la revisión, actualiza el perfil y revisa el conflicto de nuevo. En cada consulta, los demás servidores devuelven el contador más alto que han visto de quien pregunta. Así, tras restaurar una copia y volver a conectar, el siguiente cambio local lo supera. Lo mismo se aplica al contador de cada sesión de Conexión rápida. Un cambio hecho antes de esa primera conexión puede quedar sin efecto en los títulos que los demás ya conocían. Se rechazan componentes nulos, negativos o superiores a un billón y saltos del contador propio de más de diez millones en una lectura.
- **Solo desde ahora** usa la revisión de cada origen conocido al vincular. Los orígenes nuevos sin esa referencia usan la fecha de activación como filtro. El reloj de pared sigue interviniendo en la caducidad de códigos, los plazos de reintento y la validación de fechas. Una fecha adelantada más de diez minutos invalida el mensaje. Mantén sincronizados los relojes de los servidores.
- Si una película o un episodio tiene varias versiones agrupadas, por ejemplo 1080p y 4K, cuentan como un solo título. Se usa el progreso de la versión vista más recientemente, como hace Jellyfin. Lo recibido se guarda en la versión principal y un visto se aplica a todas. Los montajes distintos no comparten progreso. El montaje se reconoce por el nombre del archivo, sin contar las palabras del título ni las de la serie. En un servidor sin plugin solo se consulta la versión principal.
- **Sincronizar al quitar de vistos o borrar el progreso** viene desmarcado. Un borrado explícito de actividad conocida deja una marca con su reloj, que protege frente a copias antiguas. Aunque el borrado no se comparta, el evento anterior que sustituye tampoco se reenvía, para que otro servidor no recupere la marca. Para propagar el borrado, activa la casilla en ambos extremos de cada tramo y permite la categoría original y la dirección correspondientes. Empezar de nuevo un título y pararlo enseguida no cuenta como borrado: se conserva el progreso conocido hasta que avances en cualquiera de los servidores. Si otra cuenta vio el título de forma independiente, se pide resolver el conflicto. No se borran listas, archivos, datos de proveedores ni marcas en servidores sin el plugin.
- Las actualizaciones de posición durante la reproducción se agrupan en memoria y se guardan cada cinco segundos y al apagar normalmente. Una parada brusca puede perder los últimos segundos. Los finales y cambios manuales se guardan de inmediato. Si cambias muchos títulos seguidos, por ejemplo una serie entera, el primero se guarda al momento y los demás en esos cinco segundos. Una consulta sin cambios solo actualiza la hora en memoria.
- Cada consulta periódica indica la última respuesta que ya tiene, guardada solo en memoria. El otro servidor vuelve a calcular la actual y, si no ha cambiado, responde con su huella en lugar de reenviar todo el historial. Sin esa confirmación en directo no se reutiliza ninguna copia.
- Se reintenta consultando el origen cuando vuelve a estar accesible. Un intermediario aislado del origen no entrega a ciegas una copia almacenada. Los conflictos aplazan la escritura, los envíos a servicios externos y los envíos a un Jellyfin sin plugin. Las revocaciones se detectan al reconectar. Un conflicto sigue abierto aunque no responda el servidor que tiene la otra opción, y puedes resolverlo sin esperar a que vuelva. Si este trae después otro cambio del mismo título, se vuelve a preguntar. No hay un centro de sincronización.
- La red de pares admite hasta ocho nodos al vincular y requiere administradores de confianza. Un Jellyfin sin plugin puede incorporarse como extremo mediante Conexión rápida. La sesión de ese extremo se guarda únicamente en el servidor donde se autorizó.
- Cada recorrido prioriza vínculos directos, reserva los vecinos ya previstos y comunica los nodos alcanzados. Así se evita visitar la misma cuenta por todas las rutas de una malla. Los permisos del camino elegido se aplican en cada salto. Si retienen algo, por ejemplo porque un servidor no reenvía, se pregunta también por los demás caminos, y basta con que uno lo permita. Lo que comparte un servidor con vínculo directo se rige siempre por ese vínculo. Si un camino no responde, se conserva lo recibido de las otras ramas y se reintenta en el siguiente ciclo. El presupuesto de una consulta de red es de 11 segundos y decrece por salto. Los servidores que tardan más de un segundo pasan al final y los que no responden, detrás de ellos, para que uno apagado no deje sin tiempo a los demás. Si los lentos no caben en una consulta, se turnan. Antes de leer el cuerpo se comprueban el nombre del par y la sesión pública. El mensaje se autentica al abrirlo. Los mensajes de control admiten 8 KiB y los de datos hasta 8 MiB antes del envoltorio cifrado.
- `Compare`, `Plan` y `Activate` exigen en la cabecera `X-Sync-Proof` una prueba derivada de la clave compartida, la sesión y la operación. Sin ella se responde HTTP 401 antes de leer el cuerpo, por lo que un desconocido no puede agotar los turnos del par. Los mensajes con prueba comparten un límite por par configurado. Se permiten dos lecturas grandes simultáneas y una ráfaga de cuatro intentos fallidos. Se recupera un intento cada tres segundos. Cada mensaje autenticado devuelve su turno de inmediato. Al superar el límite se responde HTTP 429 antes de leer el cuerpo. Cambiar de sesión no reinicia el límite. Si falla el procesamiento tras autenticar el mensaje, el par recibe `Unavailable` dentro de una respuesta cifrada. El registro local indica el tipo de error sin copiar su contenido.
- Si se pierde la confirmación, el perfil muestra el vínculo pendiente y permite reintentarlo o cancelarlo. El servidor comprueba la activación con el otro extremo tras reiniciar. La propuesta original caduca a los diez minutos. Una propuesta caducada requiere una nueva invitación. Si un archivo de cuenta está dañado, se bloquean sus escrituras hasta restaurarlo y reiniciar Jellyfin. Mientras tanto, los demás servidores ven este como desconectado y conservan sus vínculos. Las escrituras se coordinan por cuenta. Un fallo al guardar o retirar un archivo se vuelve a intentar sin interrumpir las demás cuentas.

## Opciones de cada vínculo

En **Perfil → Jellyfin Personal Sync & AI**, abre **Permisos del nuevo vínculo** antes de crear o canjear el código. En un vínculo existente, abre **Permisos del vínculo** y pulsa **Guardar vínculo**. Los cambios cancelan las invitaciones pendientes de esta cuenta. Se conservan las reproducciones ya aplicadas.

- Elige **Solo recibir**, **Solo enviar**, **Bidireccional** o **En pausa** desde la perspectiva del servidor actual. Los dos extremos deben permitir el flujo. Para cada sentido hay cuatro casillas independientes, películas vistas, progreso de películas, episodios vistos y progreso de episodios. Al pausar un sentido se recuerdan sus casillas para cuando lo reanudes. La pausa también conserva los permisos de disponibilidad y de servicios externos, que no tienen efecto hasta entonces.
- **Excluir bibliotecas** se aplica a la copia local. Si un servidor intermedio carece del título, no puede conocer la biblioteca de origen. Exclúyela en el servidor que la contiene. Si dejas de ver una biblioteca excluida, su exclusión se mantiene al guardar otros permisos.
- **Reenviar actividad de otros Jellyfin** permite que B transmita a C lo recibido de A. Desactiva **Permitir que el otro servidor siga reenviando** en A para que la información se quede en B.
- Los vínculos anteriores conservan el intercambio de progreso entre Jellyfin. Las tres casillas de proveedores empiezan desmarcadas.
- **Permitir consultas de disponibilidad por este vínculo** empieza desactivado. Requiere permiso en ambos extremos, dirección y categoría compatibles. Cada servidor filtra sus copias según la biblioteca visible para el usuario vinculado y las exclusiones de salida. Se consulta primero el permiso y después se envían únicamente tipo, identificadores externos y temporadas. Si un servidor no permite la consulta por su vínculo directo, pero sí a través de otro que puede reenviarla, se usa esa ruta. Para impedirlo, desactiva en él **Permitir que el otro servidor siga reenviando**. Se usa el canal cifrado, el límite de ocho nodos y el presupuesto de tiempo de la sincronización. Una consulta no transfiere archivos, rutas, sesiones, claves de IA ni historial. Consulta [disponibilidad y avisos previos a Seerr](SEERR.md#antes-de-pedir-una-copia).
- Durante la vista previa cada intermediario consulta primero qué categorías admite su vecino. Si el vecino está en pausa, la comparación se hace sin enviarle reproducciones. Una pestaña que conserva una sesión anterior no puede cambiar permisos, importar datos ni desconectar la nueva cuenta. Actualiza el perfil si has vuelto a autorizar un servicio.

## Conectar un Jellyfin sin plugin

La casilla de disponibilidad de Conexión rápida permite consultar películas y episodios con la sesión verificada de esa cuenta. El servidor sin plugin se usa solo como extremo. La consulta tiene un presupuesto de hasta cuatro segundos, con un máximo de 10.000 filas por consulta de metadatos. Si no puede completarse, la disponibilidad es desconocida. Desactiva esta casilla si no quieres consultar ese catálogo.

En el servidor con plugin, añade la lista opcional `Jellyfin` a `sync.json` y configura `JELLYFIN_PERSONAL_SYNC_KEY` como se indica más abajo. Cada nombre debe ser único. Si ya hay pares o proveedores configurados, conserva sus entradas. El administrador del otro Jellyfin debe permitir [Conexión rápida](https://jellyfin.org/docs/general/server/quick-connect/).

```json
{
  "Enabled": true,
  "Name": "B",
  "Peers": [],
  "Jellyfin": [
    { "Name": "D", "Url": "https://d.example.test/jellyfin" }
  ]
}
```

1. En tu perfil de B abre **Jellyfin sin plugin**, elige D y selecciona el alcance. Pulsa **Conectar con D**. Introduce el código privado en tu perfil de D y vuelve a B para pulsar **Comprobar D**. El código caduca en cinco minutos.
2. Comprueba el nombre de la cuenta. El intercambio empieza en pausa. Elige la dirección, las categorías y las exclusiones. Pulsa **Guardar permisos de D**, revisa la estimación y confirma. Si el historial cambia durante el proceso, se vuelve a leer antes de escribir.
3. Para que el progreso viaje de D a A por B, permite recibir de D y activa **Reenviar lo recibido a mis otros Jellyfin**. El vínculo de B a A también debe permitir el reenvío. Para el camino inverso, permite enviar a D y activa **Reenviar actividad de otros Jellyfin** en ese enlace. B puede realizar ambos recorridos aunque carezca del título.
4. B consulta D cada cinco minutos y al pulsar **Sincronizar ahora**. Cada lectura completa tiene un máximo de dos minutos. Si D tarda más, figura sin conexión y se vuelve a intentar a los cinco minutos. Las escrituras tienen el mismo límite y continúan en la consulta siguiente. **Solo desde ahora** toma la primera lectura como referencia. Si un título aparece o vuelve a estar disponible con una reproducción anterior al vínculo o sin fecha, se espera un nuevo cambio de progreso. La actividad conserva la fecha que tenga en D, aunque B tarde días en leerla. Si D no la actualiza, por ejemplo al marcar a mano un título ya empezado, se usa la hora de la lectura. Repetir en D un título ya visto conserva su marca, aunque Jellyfin 10.11 y anteriores la quiten al empezar. Las ediciones incompatibles, los avances independientes y los vistos que se perderían quedan sin sobrescribir. Se revalida el estado antes de cada escritura, con un máximo de 100 envíos por recorrido. D puede participar como extremo de varios vínculos independientes, pero carece del protocolo de reenvío y confirmación de los pares con plugin.
5. **Desconectar de D** elimina el vínculo local al momento, aunque haya una consulta en curso, e intenta cerrar la sesión en D. Un envío ya iniciado puede llegar a completarse. Si falla, ciérrala también desde D. Lo ya aplicado se conserva.

Conexión rápida crea una sesión de usuario convencional con sus permisos. Úsala solo en servidores de confianza. B guarda el token cifrado, asociado a la cuenta, al dispositivo y a la URL autorizada. El tráfico entre B y D usa HTTPS. La actividad recibida por Conexión rápida no se envía a Trakt, AniList ni MyAnimeList, incluso si permites el reenvío a otros Jellyfin. La capa de cifrado adicional entre plugins y las conexiones compartidas de proveedores solo están disponibles entre pares compatibles. Para detectar cambios, B consulta el catálogo visible y los estados de esa cuenta, incluso en modo de solo envío. Procura que los proxies no registren parámetros de Conexión rápida.

## Servicios externos · compilación local

### Configuración del administrador

Añade `Providers` al mismo archivo `sync.json` solo en la instancia que va a guardar la autorización. Si solo usas servicios externos, puedes dejar `Peers` vacío. Omite las propiedades del proveedor que no utilices.

```json
{
  "Enabled": true,
  "Name": "A",
  "Peers": [],
  "Providers": {
    "TraktId": "<client_id de Trakt>",
    "TraktSecret": "<client_secret de Trakt>",
    "AniListId": "<client_id numérico de AniList>",
    "MalId": "<client_id de MyAnimeList>",
    "MalRedirectUri": "http://localhost:8765/callback"
  }
}
```

Define en el proceso de Jellyfin la variable `JELLYFIN_PERSONAL_SYNC_KEY` con 32 bytes aleatorios en base64 estándar. Genera una clave independiente de las claves entre servidores y mantenla estable entre reinicios. Guarda esta clave por separado de las copias del directorio de datos. El plugin usa AES-256-GCM y asocia cada credencial a su cuenta local y proveedor. Si se pierde esa clave habrá que desconectar y volver a autorizar. Los administradores que controlan la instancia pueden acceder al proceso y sus secretos. Las claves de IA carecen de permisos para estas operaciones.

Utiliza una aplicación registrada para [Trakt](https://developer.trakt.tv/docs/authentication-oauth) y configura en [AniList](https://docs.anilist.co/guide/auth/) el retorno `https://anilist.co/api/v2/oauth/pin`. El perfil utiliza HTTPS para las autorizaciones, salvo en el equipo local. No compartas códigos, secretos ni tokens con agentes o grupos.

En [MyAnimeList](https://myanimelist.net/apiconfig/references/authorization), registra exactamente la misma URL de retorno que en `MalRedirectUri`. Usa un retorno HTTPS de confianza o una dirección de bucle local. Añade `MalSecret` únicamente si el tipo de aplicación requiere un secreto. La autorización usa PKCE y un valor de estado ligado a la cuenta local, de un solo uso y válido diez minutos.

### Conectar, importar y enviar

1. Abre **Servicios externos** en tu perfil. En Trakt, solicita un código, autorízalo en la página indicada y pulsa **Comprobar autorización**. Para AniList, abre **Autorizar en AniList**, copia el token privado de la página del proveedor y pégalo solo en tu perfil de Jellyfin. En MyAnimeList pulsa **Conectar MyAnimeList** y abre **Autorizar en MyAnimeList**. Tras autorizar, pega la URL completa de respuesta en el campo privado y pulsa **Validar MyAnimeList**. Con un retorno local puede aparecer un error de conexión en el navegador. Copia la dirección sin compartirla. Las conexiones nuevas empiezan sin envíos.
2. En **Traer datos para revisar**, elige vistos o valoraciones y selecciona la página. Trakt consulta 100 entradas por página y AniList y MyAnimeList consultan 50 cada uno. Los episodios se consultan por lotes y se omiten los que tengan varias copias ambiguas. La importación tiene un máximo de 200 cambios por lote. Abre **Importaciones e historial** para revisar, confirmar, rechazar o deshacer. Si una página de series supera el límite, confirma los cambios revisados y vuelve a pedir la página para obtener los restantes. Los lotes de un proveedor desconectado no se pueden confirmar.
3. Para enviar, marca las categorías y guarda el servicio. Elige sincronización manual, cada minuto, cada 15 minutos, cada hora o diaria. **Sincronizar ahora** anticipa la consulta. Al cambiar el alcance, el servidor guarda la revisión de cada origen accesible. Para los vínculos consulta únicamente los contadores. Si un origen está desconectado, aparece después o aún no tiene una referencia guardada, la primera lectura establece su punto de partida. Solo se envían cambios posteriores. Un reloj atrasado no descarta esos cambios. La fecha original se conserva para el historial del servicio. El envío automático compara los relojes de los cambios compatibles de cada título. Si hay avances independientes o ediciones dudosas, aplaza el envío. Al resolver el conflicto se envía la actividad elegida, con su fecha original y una sola vez. Si varios servidores llegan por separado al mismo estado, se envía una de las actividades. El límite es de cinco operaciones por ciclo y cuenta externa. Si quedan más, continúan en la siguiente consulta sin esperar todo el intervalo elegido. En Trakt se deja algo más de un segundo entre envíos. Si el servicio no reconoce un título, se omite ese envío y siguen los demás. Los títulos que ya fallaron pasan al final. En AniList y MyAnimeList, un episodio espera a los anteriores de su serie que sigan pendientes.
4. Trakt recibe vistos y posiciones de películas y episodios con identificadores compatibles. AniList y MyAnimeList reciben episodios vistos de la primera temporada con el identificador de serie del servicio y numeración consecutiva. Se omiten saltos y series pausadas o abandonadas. La serie pasa a la lista de las que estás viendo y, con el último episodio, a la de completadas. De un archivo con varios episodios reciben el último, mientras que Trakt recibe solo el que identifican sus metadatos. No se convierte el porcentaje de reproducción en episodios vistos. Los proveedores no reciben notas automáticamente.
5. **Desconectar** elimina la autorización guardada al momento, aunque haya un envío en curso, que puede llegar a completarse. El plugin solicita la revocación en Trakt. Si falla o usas AniList o MyAnimeList, revoca también en el proveedor.

### Enviar a Trakt desde el servidor que tiene tu cuenta

1. Si Trakt está en A, autorízalo únicamente en A. Elige las categorías y marca **Enviar también lo que vea en mis Jellyfin vinculados**. En B y C no aparece la cuenta de A ni hay una acción para usarla. Se aplica el mismo criterio a AniList y MyAnimeList.
2. En ambos extremos de C ↔ B y B ↔ A permite el paso de actividad para Trakt. Comprueba el sentido del progreso y el reenvío en B. El permiso de un servicio parte desactivado. B puede retransmitir aunque no tenga la película.
3. Si ves una película en C, A recibe el evento original y usa su propia autorización. Para cada proveedor viaja una marca que distingue una entrega confirmada de una reservada por un servidor anterior. Si C o B ya se encarga del envío, A lo omite. Una cuenta configurada en modo manual necesita que pulses **Sincronizar ahora** allí. No se transfieren credenciales, identificadores de conexión ni una lista de cuentas remotas.
4. Antes de llamar al proveedor se registra el identificador del evento. Si se pierde la respuesta, se consulta el estado hasta tres veces con un intervalo mínimo de diez minutos mientras el evento siga disponible. Si la consulta demuestra que el envío no llegó, se repite. Las consultas que no obtienen respuesta no cuentan. Una pausa de Trakt sin confirmar no se repite, porque desaparece al terminar el título. Si no hubo conexión o el servicio respondió 403 o 503, el envío se aplaza 15 minutos, también con una frecuencia horaria o diaria. Una reproducción se da por recibida en Trakt si coinciden la hora y al menos un identificador. Cerrar la página no interrumpe un envío ya iniciado. Al desconectar una cuenta se conservan los recibos confirmados e inciertos mientras haya vínculos activos, sin las credenciales. El registro se compacta al superar 4.096 entradas y guarda por origen la mayor revisión retirada para impedir que se repita un envío. Un evento retrasado por debajo de ese límite puede omitirse, pero un servidor con el reloj adelantado no invalida los eventos de los demás.
5. La deduplicación se aplica por evento y servicio a lo largo de la ruta. Para evitar carreras entre ramas independientes, configura cada proveedor en un único servidor. Dos copias desconectadas, una restauración de datos o un proveedor sin operaciones idempotentes impiden garantizar una única escritura en todos los escenarios.

### Letterboxd

En **Letterboxd → Importar o exportar CSV**, elige `ratings.csv` para notas o `watched.csv` para vistos. El navegador procesa hasta 16 MiB y envía al servidor páginas de 200 filas, sin reseñas ni URL. Se compara por identificador o título completo y año. Las coincidencias dudosas se omiten. Confirma los cambios en el historial. Una nota por sí sola no marca la película como vista.

**Descargar películas vistas** genera un archivo para el [importador de Letterboxd](https://letterboxd.com/importing-data/). Incluir las notas es opcional, con redondeo a enteros de 1 a 10. Revisa los títulos antes de aceptarlos en Letterboxd. El archivo queda en tu equipo. No hay acceso automático a la API de Letterboxd.

### Peticiones de películas y series

La [integración opcional con Seerr](SEERR.md) funciona por cuenta y por clave de agente. Las peticiones y la clave de servidor de Seerr se quedan en la instancia que las gestiona. Los enlaces entre servidores no habilitan esta función.

## Pruebas

El laboratorio reproducible usa imágenes locales de Jellyfin 12.4, Nginx Alpine y Python 3.12 Slim, OpenSSL, FFmpeg y una compilación Release del plugin. Ejecuta los comandos en la raíz del proyecto. La configuración se crea una sola vez en `.work/cluster`. Todas las redes son internas. La autoridad de certificación temporal solo se monta dentro del laboratorio. El simulador de Trakt, AniList, MyAnimeList y Seerr acepta exclusivamente los valores ficticios de las pruebas.

```powershell
dotnet build src/Jellyfin.Plugin.PersonalAI.csproj -c Release -v q /clp:ErrorsOnly
dotnet build tests/Tests.csproj -c Release -v q /clp:ErrorsOnly
dotnet tests/bin/Release/net10.0/Tests.dll
python -I tests/lab_setup.py
python -I tests/lab_load.py prepare 1000
docker compose -f .work/cluster/compose.json up -d --pull never
& .\tests\verify_lab.ps1
docker compose -f .work/cluster/compose.json down --volumes
```

La fase `seerr` comprueba la conexión HTTPS a un simulador, el aislamiento de dos usuarios, la separación entre proponer y enviar, la confirmación del titular, las cuotas independientes de películas y temporadas, la revocación y el rechazo de identificadores de usuario en el cuerpo de la petición. A y B tienen acceso al simulador. La fase `availability` comprueba que una película presente en C se detecta desde A a través de B y que solo la confirmación del titular en A crea la petición.

La suite `services` utiliza la implementación del plugin en las tres instancias. La fase `versions` comprueba una película con dos versiones en A y una en C. La fase `provider_order` reproduce un avance desde el 10 % en A hasta el 50 % en C. Con dos consultas consecutivas desde B, el simulador de Trakt debe recibir solo el 50 %. Verifica los sentidos de transferencia, las bibliotecas excluidas, la prohibición de reenvío en origen, la separación de cuentas, la confirmación y reversión de notas y el bloqueo de un lote cuando cambian los permisos. También prueba que importar un visto y editar después su nota no produce una reproducción nueva. Con Trakt autorizado solo en A, la fase `services_skew` detiene C, retrasa 13 minutos la fecha de un evento sintético en disco y vuelve a arrancar C. Comprueba que el cambio atraviesa B y genera un único envío desde A. El reloj del equipo permanece intacto. Con A y C autorizados se comprueban la reserva en origen y el recibo tras desconectar C. Las pruebas no acreditan el funcionamiento con cuentas reales ni la conectividad por Internet.

La prueba de caída de C lanza dos actualizaciones simultáneas desde A. Ambas deben identificar al servidor ausente sin marcar B como desconectado. Las pruebas de almacenamiento también comprueban que una consulta concurrente no repita escrituras y que un cambio de permisos descarte el resultado pendiente.

El script comprueba que las siete redes sean internas y que estén los nueve contenedores previstos. Cada Jellyfin solo tiene acceso a su red local. El tráfico entre sedes pasa por sus pasarelas. B y C disponen de redes de control separadas para las pruebas de desconexión. D ejecuta Jellyfin sin el plugin. No se publican puertos en el equipo. Tras ejecutar `down`, retira el directorio desechable `.work/cluster`, que contiene certificados y credenciales ficticias.

Para probar la interfaz con jsdom disponible en Node.js, ejecuta `node --check src/Web/profile.js` y `node tests/profile.cjs`. Las pruebas de .NET comprueban además el cifrado y la deduplicación de 10.000 eventos, los permisos, la identificación de episodios y el aislamiento de un archivo de cuenta dañado.

### Resultados del laboratorio local

- A envió a C una pausa en 47 min 32 s a través de B sin película. Se verificaron la vuelta de un visto, el retroceso voluntario, las dos modalidades de vínculo, los conflictos, las rutas circulares y la separación entre usuarios.
- Se rechazó el canje de una segunda cuenta de B antes de exponer el historial. Con C congelado, A recibió una respuesta parcial e identificó a C como inactivo mientras B siguió accesible. Al quitar un visto con B desconectado y reiniciar B, la marca llegó a C al volver la red. Una reproducción posterior volvió a establecer una posición.
- Las pruebas en memoria cubren las 1.024 topologías no dirigidas de cinco nodos. Una malla completa de ocho cuentas necesitó siete lecturas. También se simularon una copia restaurada y un rebobinado con trece minutos de diferencia entre las horas de los dos eventos.
- Al perder la respuesta de activación, el vínculo se recuperó al reiniciar B. Se verificó la revocación durante un corte y la recuperación con C aislado mientras B se reiniciaba. Tras añadir la película a B, la cuenta vinculada recibió los 52 min 30 s y la segunda cuenta permaneció a cero.
- D permitió iniciar y cerrar una sesión con Conexión rápida, comprobar la cuenta antes de abrir el intercambio y sincronizar en ambas direcciones con A a través de B. El contador de reproducciones, los favoritos y la nota de D se conservaron.
- Con 1.000 películas sintéticas en A y C se replicaron 266 cambios. El filtro de vistos retuvo ocho pausas hasta habilitarlas. Tres repeticiones posteriores produjeron cero cambios. Otra prueba separó dos montajes distintos de una película, transmitió la pausa y el final de un episodio y comprobó una sola escritura por simulador de AniList y MyAnimeList.
- El laboratorio no acredita autorizaciones reales de proveedores ni conectividad por Internet público. Las pruebas no modifican el catálogo público ni el servidor de producción.
