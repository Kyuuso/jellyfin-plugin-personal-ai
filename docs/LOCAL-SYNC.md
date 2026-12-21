# Jellyfin Personal Sync & AI · rama local de desarrollo

La función viene desactivada. No se ha cambiado el número del plugin, el manifiesto ni el catálogo publicado. Las pruebas usan Jellyfin 12.4, cuentas ficticias y una copia local del plugin. No instales esta compilación en producción.

## Configuración de laboratorio

En cada instancia guarda `sync.json` dentro de `DataPath/personal-ai`. Los administradores deben acordar los nombres y autorizar explícitamente al otro servidor. Usa identificadores ASCII de hasta 64 caracteres, sin comas ni espacios en los extremos. Solo se admiten URL HTTPS con certificado válido. Configura un secreto diferente por pareja de servidores, generado a partir de 32 bytes aleatorios codificados en base64 o base64url. Guárdalo fuera del repositorio y restringe los permisos del archivo y las copias de seguridad. La cuenta de usuario no recibe ese secreto.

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

El receptor entrega un identificador de sesión público mediante HTTP 428 al empezar, al reiniciar o al rotar la sesión. El cliente repite la solicitud una vez con la nueva sesión. Las claves de AES-256-GCM se derivan con HKDF-SHA256 de la clave del par, la sesión, los servidores, el sentido, la operación y el tipo de mensaje. Cada petición autenticada se acepta una vez por sesión. La respuesta se asocia a la petición concreta. La sesión se renueva tras cinco minutos o 8192 peticiones aceptadas. El límite de datos sin codificar es 16 MiB. Si usas un proxy, permite hasta 24 MiB para el cuerpo codificado.

**Migración desde el prototipo anterior.** Detén la sincronización de ambos extremos, actualiza ambos plugins y reemplaza la clave de cada pareja por una nueva. El prototipo anterior enviaba la clave en una cabecera HTTPS. La compilación nueva rechaza esa cabecera y los mensajes sin cifrar. Conserva los nombres de los pares, los archivos de cuentas y los vínculos existentes. Si una clave no alcanza 32 bytes al decodificarla o se reutiliza para dos vecinos de un mismo servidor, la sincronización de esa instancia queda desactivada.

## Vinculación

1. En el perfil web de A, abre **Jellyfin Personal Sync & AI → Sincronización entre cuentas**, elige B y selecciona **Solo desde ahora** o **Combinar el historial existente**. Pulsa **Crear invitación**. Guárdala en privado.
2. En la otra cuenta, selecciona A, elige el mismo modo, pega el código de un solo uso y pulsa **Vista previa**. El código caduca a los diez minutos. La comparación puede compartir con los servidores autorizados identificadores de títulos y posiciones antes de realizar escrituras.
3. Revisa los cambios previstos en cada destino. Cancela o pulsa **Confirmar y vincular**. Si la situación ha cambiado, genera otra invitación. Repite desde la misma cuenta de B hacia C si quieres que el progreso llegue también a C.
4. **Sincronizar ahora** anticipa la consulta periódica de 30 segundos. Si aparecen posiciones incompatibles, selecciona en el perfil cuál quieres conservar. **Desvincular** corta la ruta sin borrar lo ya aplicado.

## Comportamiento y límites de esta prueba

- Cada origen conserva los últimos cambios en `DataPath/personal-ai/sync`. Los enlaces usan credenciales propias. Las claves de IA no autorizan la vinculación ni la sincronización. Trata los archivos de sincronización y sus copias como privados.
- Los vecinos consultan los orígenes conectados, conservando el identificador de cada cambio y su orden causal. El intermediario puede conocer los identificadores y avances aunque no tenga la película. No se transfieren archivos multimedia ni contraseñas de Jellyfin.
- Solo se aplican coincidencias visibles y únicas con identificadores compatibles. La tolerancia de duración es el menor valor entre el 0,5 % y 60 segundos. La identificación de ediciones es conservadora y limitada a etiquetas reconocidas. Los capítulos requieren identificador propio o identificación de serie y numeración coincidente.
- Se preservan notas, favoritos y contadores de reproducción. La marca de visto no se borra al repetir un título. La sincronización no propaga desmarcados ni las escrituras de importaciones. Al aplicar un cambio no se emite otro evento de reproducción.
- Se reintenta consultando el origen cuando vuelve a estar accesible. Un intermediario aislado del origen no entrega a ciegas una copia almacenada. Los conflictos aplazan la escritura y las revocaciones se detectan al reconectar. No hay un centro de sincronización.
- Este prototipo requiere el plugin en todos los servidores y administradores de confianza. Está limitado a redes pequeñas. Quedan pendientes las pruebas de carga con catálogos grandes, los fallos durante la activación del enlace y las conexiones a servidores sin plugin.

## Opciones de cada vínculo

En **Perfil → Jellyfin Personal Sync & AI**, abre **Permisos del nuevo vínculo** antes de crear o canjear el código. En un vínculo existente, abre **Permisos del vínculo** y pulsa **Guardar vínculo**. Los cambios cancelan las invitaciones pendientes de esta cuenta. Se conservan las reproducciones ya aplicadas.

- Elige **Solo recibir**, **Solo enviar**, **Bidireccional** o **En pausa** desde la perspectiva del servidor actual. Los dos extremos deben permitir el flujo. Para cada sentido hay cuatro casillas independientes, películas vistas, progreso de películas, episodios vistos y progreso de episodios.
- **Excluir bibliotecas** se aplica a la copia local. Si un servidor intermedio carece del título, no puede conocer la biblioteca de origen. Exclúyela en el servidor que la contiene.
- **Reenviar actividad de otros Jellyfin** permite que B transmita a C lo recibido de A. Desactiva **Permitir que el otro servidor siga reenviando** en A para que la información se quede en B.
- Los vínculos anteriores conservan el intercambio de progreso entre Jellyfin. Las dos casillas de proveedores empiezan desmarcadas.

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
    "AniListId": "<client_id numérico de AniList>"
  }
}
```

Define en el proceso de Jellyfin la variable `JELLYFIN_PERSONAL_SYNC_KEY` con 32 bytes aleatorios en base64 estándar. Genera una clave independiente de las claves entre servidores y mantenla estable entre reinicios. Guarda esta clave por separado de las copias del directorio de datos. El plugin usa AES-256-GCM y asocia cada credencial a su cuenta local y proveedor. Si se pierde esa clave habrá que desconectar y volver a autorizar. Los administradores que controlan la instancia pueden acceder al proceso y sus secretos. Las claves de IA carecen de permisos para estas operaciones.

Utiliza una aplicación registrada para [Trakt](https://developer.trakt.tv/docs/authentication-oauth) y configura en [AniList](https://docs.anilist.co/guide/auth/) el retorno `https://anilist.co/api/v2/oauth/pin`. El perfil utiliza HTTPS para las autorizaciones, salvo en el equipo local. No compartas códigos, secretos ni tokens con agentes o grupos.

### Conectar, importar y enviar

1. Abre **Servicios externos** en tu perfil. En Trakt, solicita un código, autorízalo en la página indicada y pulsa **Comprobar autorización**. Para AniList, abre **Autorizar en AniList**, copia el token privado de la página del proveedor y pégalo solo en tu perfil de Jellyfin. La conexión nueva empieza sin envíos.
2. En **Traer datos para revisar**, elige vistos o valoraciones y selecciona la página. Trakt consulta 100 entradas por página y AniList 50. La importación tiene un máximo de 200 cambios por lote. Abre **Importaciones e historial** para revisar, confirmar, rechazar o deshacer. Si una página de series supera el límite, confirma los cambios revisados y vuelve a pedir la página para obtener los restantes. Los lotes de un proveedor desconectado no se pueden confirmar.
3. Para enviar, marca las categorías y guarda el servicio. Elige sincronización manual, cada minuto, cada 15 minutos, cada hora o diaria. **Sincronizar ahora** anticipa la consulta. Cambiar el alcance inicia un periodo nuevo. Solo se transmite actividad posterior a la autorización. El envío automático toma el último estado de cada título, hasta cinco operaciones por ciclo y cuenta externa.
4. Trakt recibe vistos y posiciones de películas y episodios con identificadores compatibles. AniList recibe episodios vistos de la primera temporada con ID AniList de serie y numeración consecutiva. Se omiten saltos y series pausadas o abandonadas. No se convierte el porcentaje de reproducción en episodios vistos. Los proveedores no reciben notas automáticamente.
5. **Desconectar** elimina la autorización guardada y deja de ofrecerla. El plugin solicita la revocación en Trakt. Si falla o usas AniList, revoca también en el proveedor.

### Usar desde A una cuenta configurada en C

1. En C autoriza el servicio, marca lo que se puede enviar y **Ofrecer esta conexión a mis Jellyfin autorizados**. Guarda la configuración.
2. En cada extremo de A ↔ B y B ↔ C habilita el proveedor en **Permisos del vínculo**. Revisa las direcciones y el reenvío. Los datos deben poder viajar de A a C y las confirmaciones volver a A.
3. En A pulsa **Sincronizar ahora**, abre el proveedor, selecciona las categorías y pulsa **Usar Trakt de C** o **Usar AniList de C**. Cada perfil elige un único destino por proveedor. La autorización y el token permanecen en C. B puede retransmitir aunque no tenga la película. En A se puede dejar de usar la conexión en cualquier momento.
4. El emisor registra el identificador de cada cambio antes de llamar al proveedor. Si la respuesta se pierde, comprueba el estado hasta tres veces con un intervalo mínimo de diez minutos mientras el cambio siga disponible. Una operación incierta no se reenvía a ciegas. El emisor comunica hasta 128 identificadores de entregas confirmadas por conexión. Un proveedor sin idempotencia no permite garantizar exactamente una entrega ante cualquier fallo. Si una instancia no está disponible, los demás Jellyfin pueden seguir usando sus vínculos activos.

### Letterboxd

En **Letterboxd → Importar o exportar CSV**, elige `ratings.csv` para notas o `watched.csv` para vistos. El navegador procesa hasta 16 MiB y envía al servidor páginas de 200 filas, sin reseñas ni URL. Se compara por identificador o título completo y año. Las coincidencias dudosas se omiten. Confirma los cambios en el historial. Una nota por sí sola no marca la película como vista.

**Descargar películas vistas** genera un archivo para el [importador de Letterboxd](https://letterboxd.com/importing-data/). Incluir las notas es opcional, con redondeo a enteros de 1 a 10. Revisa los títulos antes de aceptarlos en Letterboxd. El archivo queda en tu equipo. No hay acceso automático a la API de Letterboxd.

## Pruebas

El laboratorio reproducible usa imágenes locales de Jellyfin 12.4, Nginx Alpine y Python 3.12 Slim, OpenSSL, FFmpeg y una compilación Release del plugin. Ejecuta los comandos en la raíz del proyecto. La configuración se crea una sola vez en `.work/cluster`. Todas las redes son internas. La autoridad de certificación temporal solo se monta dentro del laboratorio. El simulador de Trakt y AniList acepta exclusivamente los valores ficticios de las pruebas.

```powershell
dotnet build src/Jellyfin.Plugin.PersonalAI.csproj -c Release -v q /clp:ErrorsOnly
python -I tests/lab_setup.py
docker compose -f .work/cluster/compose.json up -d --pull never
docker compose -f .work/cluster/compose.json exec -T tester python -I tests/lab_services.py setup
docker compose -f .work/cluster/compose.json exec -T tester python -I tests/lab_services.py run
docker compose -f .work/cluster/compose.json exec -T tester python -I tests/lab_services.py prepare
docker compose -f .work/cluster/compose.json exec -T tester python -I tests/lab_services.py services
docker compose -f .work/cluster/compose.json down --volumes
```

La suite `services` utiliza la implementación del plugin en las tres instancias. Verifica los sentidos de transferencia, las bibliotecas excluidas, la prohibición de reenvío en origen, la separación de cuentas, la confirmación y reversión de notas y el bloqueo de un lote cuando cambian los permisos. También prueba que importar un visto y editar después su nota no produce una reproducción nueva. A elige el destino que ofrece C a través de B y el proveedor simulado registra una única pausa al 50 %. Revocar la conexión corta los envíos externos. Las pruebas no acreditan el funcionamiento con cuentas reales ni la conectividad por Internet.

Para repetir los cortes con este montaje, usa `tests/lab_services.py` en el contenedor tester con los pasos descritos abajo. Desconecta únicamente la pasarela `jpsync-local-check-gw-b-1` de `jpsync-local-check_wan` y conecta de nuevo con el alias `gw-b`. El cliente de pruebas dispone de una red de control independiente. Tras terminar, retira los contenedores y elimina los certificados, datos y contraseñas temporales de la carpeta de laboratorio creada para la prueba.

`tests/SyncChecks.cs` comprueba causalidad, reloj adelantado, selección de capítulos, ediciones y filtros por enlace. `tests/profile.cjs` prueba el perfil con un servidor simulado. `tests/isolated_sync.py` requiere tres instancias de laboratorio denominadas LocalSync-a, LocalSync-b y LocalSync-c en los puertos de bucle local 19547 a 19549, usuarios Testa, Testb, Testc y Otherb, y una contraseña aleatoria temporal en `.work/cluster/fake-password`. Solo A y C contienen la misma película ficticia de 100 minutos con TMDb 67890.

En la prueba de redes independientes cada Jellyfin se conectó exclusivamente a su propia red Docker interna, sin ruta directa hacia los otros dos. Tres proxies distintos se comunicaron por una red de tránsito simulada. Cada entrada usó su propio nombre, certificado TLS y prefijo de URL. Los puertos de bucle local solo los usó el cliente de prueba. No fue una prueba por Internet público.

El recorrido básico se ejecuta con `python -I tests/isolated_sync.py`. Para probar cortes, utiliza el mismo comando con un argumento por paso. Ejecuta `prepare`, desconecta la pasarela de B de la red de tránsito, ejecuta `offline`, reinicia B y reconecta su pasarela. Ejecuta `catchup` y `automatic`. Desconecta de nuevo la pasarela de B, ejecuta `revoke`, reconéctala y termina con `check_revoked`.

El 20/12/2026 se verificaron los seis bloqueos directos del puerto 8096 y las seis rutas TLS 1.3. C recibió 47 min 32 s de A sin copia local en B. La prueba cubrió avance en sentido inverso, retroceso voluntario, finalización, duplicados, un enlace directo adicional, conflictos, revocación durante el corte, recepción automática y recuperación de 50 min 20 s después de reiniciar B. Al añadir la película a B en una prueba posterior, solo la cuenta vinculada recibió el avance de 47 min 32 s.

El 21/12/2026 se repitió la prueba con el cifrado por tramo, tres redes internas de Jellyfin, tres proxies TLS 1.3 y un cliente de pruebas aislado. Se comprobó el nombre y el GUID del plugin en cada instancia, el rechazo de cuerpos sin cifrar y de la cabecera anterior, el avance de 47 min 32 s sin copia en B, la recuperación a 50 min 20 s tras el corte y reinicio, la actualización automática y la revocación. En este laboratorio, el cliente accedía a cada proxy por la red de pruebas sin publicar puertos en el equipo. La interfaz se probó por separado con el perfil simulado.

La última ejecución de la rama con servicios externos registró 272 peticiones entre servidores que terminaron correctamente con TLS 1.3 y contenido cifrado. El doble de Trakt registró una sola escritura al 50 %. Pasaron 169 comprobaciones .NET y la prueba del perfil web con jsdom. Quedan pendientes las cuentas reales de proveedor, la prueba por Internet público y la validación con catálogos grandes.
