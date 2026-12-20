# Sincronización entre cuentas · rama local de desarrollo

La función viene desactivada. No se ha cambiado el número del plugin, el manifiesto ni el catálogo publicado. Las pruebas usan Jellyfin 12.4, cuentas ficticias y una copia local del plugin. No instales esta compilación en producción.

## Configuración de laboratorio

En cada instancia guarda `sync.json` dentro de `DataPath/personal-ai`. Los administradores deben acordar los nombres y autorizar explícitamente al otro servidor. Solo se admiten URL HTTPS con certificado válido. Configura un secreto aleatorio diferente por pareja de servidores, con al menos 32 bytes aleatorios codificados en base64. Guárdalo fuera del repositorio. La cuenta de usuario no recibe ese secreto.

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

## Vinculación

1. En el perfil web de A, abre **Integraciones de IA → Sincronización entre cuentas**, elige B y selecciona **Solo desde ahora** o **Combinar el historial existente**. Pulsa **Crear invitación**. Guárdala en privado.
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

## Pruebas

`tests/SyncChecks.cs` comprueba causalidad, reloj adelantado, selección de capítulos, ediciones y filtros por enlace. `tests/profile.cjs` prueba el perfil con un servidor simulado. `tests/isolated_sync.py` requiere tres instancias de laboratorio denominadas LocalSync-a, LocalSync-b y LocalSync-c en los puertos de bucle local 19547 a 19549, usuarios Testa, Testb, Testc y Otherb, y una contraseña aleatoria temporal en `.work/cluster/fake-password`. Solo A y C contienen la misma película ficticia de 100 minutos con TMDb 67890.

En la prueba de redes independientes cada Jellyfin se conectó exclusivamente a su propia red Docker interna, sin ruta directa hacia los otros dos. Tres proxies distintos se comunicaron por una red de tránsito simulada. Cada entrada usó su propio nombre, certificado TLS y prefijo de URL. Los puertos de bucle local solo los usó el cliente de prueba. No fue una prueba por Internet público.

El recorrido básico se ejecuta con `python -I tests/isolated_sync.py`. Para probar cortes, utiliza el mismo comando con un argumento por paso. Ejecuta `prepare`, desconecta la pasarela de B de la red de tránsito, ejecuta `offline`, reinicia B y reconecta su pasarela. Ejecuta `catchup` y `automatic`. Desconecta de nuevo la pasarela de B, ejecuta `revoke`, reconéctala y termina con `check_revoked`.

El 20/12/2026 se verificaron los seis bloqueos directos del puerto 8096 y las seis rutas TLS 1.3. C recibió 47 min 32 s de A sin copia local en B. La prueba cubrió avance en sentido inverso, retroceso voluntario, finalización, duplicados, un enlace directo adicional, conflictos, revocación durante el corte, recepción automática y recuperación de 50 min 20 s después de reiniciar B. Al añadir la película a B en una prueba posterior, solo la cuenta vinculada recibió el avance de 47 min 32 s.
