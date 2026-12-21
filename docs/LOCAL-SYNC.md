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

## Servicios externos · propuesta y simulación local

Los conectores de AniList y Trakt aún no forman parte del plugin. El modelo propuesto mantiene los servicios externos aislados por defecto. El usuario debe autorizar cada dirección, tipo de dato y reenvío. Vincular dos cuentas de Jellyfin por sí solo no da permiso para enviar nada a terceros.

Manuel podría elegir **Usar mi conexión de AniList de A** en B. La cuenta vinculada en A confirmaría el permiso concreto, por ejemplo actualizar episodios y conservar las notas. A conservaría el token OAuth y ejecutaría esas operaciones. B solo conocería el identificador de la autorización y su alcance. Desvincular una cuenta o revocar la autorización impediría usar el permiso, también para trabajos en espera. Si A está desconectado, el trabajo pendiente espera. Para que B pueda operar por su cuenta hace falta autorizarlo con el proveedor. Nunca se emparejan cuentas por compartir nombre.

Cada cuenta externa tendría un solo emisor autorizado entre los servidores vinculados. Puede ser A para AniList y C para Trakt. El resto de Jellyfin continúa sincronizándose sin servidor maestro. Cada emisor registra de forma duradera la combinación de destino, identificador original del cambio y operación antes de escribir. Devuelve un justificante sin credenciales a los participantes autorizados, separado del progreso para poder llegar más tarde. Una confirmación de una cuenta no sirve para otra. Si se pierde la respuesta, el emisor contrasta el estado con el proveedor y, si el resultado sigue siendo incierto, solicita revisión antes de repetir. No se garantiza entrega exactamente una vez ante un proveedor sin soporte de idempotencia. Una nueva reproducción real tiene otro identificador.

La simulación `python -I tests/isolated_services.py` requiere los datos ficticios del paso `prepare` de la prueba de redes bajo `.work/cluster/{a,b,c}/keys/sync`. Comprueba los permisos con un episodio ficticio y utiliza el mismo cambio de los tres servidores para probar una escritura concurrente, pérdida de respuesta, reinicio, confirmación y dos cuentas externas. No llama a proveedores, no intercambia credenciales y no instala un servicio en Jellyfin. La simulación utiliza un registro SQLite local de prueba. Aún hay que implementar el transporte de permisos y confirmaciones, la consulta real al proveedor, la gestión de credenciales y la interfaz.

## Pruebas

`tests/SyncChecks.cs` comprueba causalidad, reloj adelantado, selección de capítulos, ediciones y filtros por enlace. `tests/profile.cjs` prueba el perfil con un servidor simulado. `tests/isolated_sync.py` requiere tres instancias de laboratorio denominadas LocalSync-a, LocalSync-b y LocalSync-c en los puertos de bucle local 19547 a 19549, usuarios Testa, Testb, Testc y Otherb, y una contraseña aleatoria temporal en `.work/cluster/fake-password`. Solo A y C contienen la misma película ficticia de 100 minutos con TMDb 67890.

En la prueba de redes independientes cada Jellyfin se conectó exclusivamente a su propia red Docker interna, sin ruta directa hacia los otros dos. Tres proxies distintos se comunicaron por una red de tránsito simulada. Cada entrada usó su propio nombre, certificado TLS y prefijo de URL. Los puertos de bucle local solo los usó el cliente de prueba. No fue una prueba por Internet público.

El recorrido básico se ejecuta con `python -I tests/isolated_sync.py`. Para probar cortes, utiliza el mismo comando con un argumento por paso. Ejecuta `prepare`, desconecta la pasarela de B de la red de tránsito, ejecuta `offline`, reinicia B y reconecta su pasarela. Ejecuta `catchup` y `automatic`. Desconecta de nuevo la pasarela de B, ejecuta `revoke`, reconéctala y termina con `check_revoked`.

El 20/12/2026 se verificaron los seis bloqueos directos del puerto 8096 y las seis rutas TLS 1.3. C recibió 47 min 32 s de A sin copia local en B. La prueba cubrió avance en sentido inverso, retroceso voluntario, finalización, duplicados, un enlace directo adicional, conflictos, revocación durante el corte, recepción automática y recuperación de 50 min 20 s después de reiniciar B. Al añadir la película a B en una prueba posterior, solo la cuenta vinculada recibió el avance de 47 min 32 s.

El 21/12/2026 se repitió la prueba con el cifrado por tramo, tres redes internas de Jellyfin, tres proxies TLS 1.3 y un cliente de pruebas aislado. Se comprobó el nombre y el GUID del plugin en cada instancia, el rechazo de cuerpos sin cifrar y de la cabecera anterior, el avance de 47 min 32 s sin copia en B, la recuperación a 50 min 20 s tras el corte y reinicio, la actualización automática y la revocación. En este laboratorio, el cliente accedía a cada proxy por la red de pruebas sin publicar puertos en el equipo. La interfaz se probó por separado con el perfil simulado.
