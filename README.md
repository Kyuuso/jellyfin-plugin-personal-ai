# Personal AI para Jellyfin

**Jellyfin 12.4 · .NET 10 · [Descargas](https://github.com/Kyuuso/jellyfin-plugin-personal-ai/releases) · [English](README.en.md)**

Desde su perfil web, cada usuario crea claves independientes para agentes y puede revocarlas. No se comparte nada antes de crear una clave. La clave personal se muestra una sola vez. No se admite una clave de administrador de Jellyfin para gestionar las autorizaciones.

Las consultas son de solo lectura y respetan las bibliotecas de la cuenta. Cada clave puede incluir historial, favoritos, contenido en curso, catálogo y estadísticas. El resumen agrupa los episodios por serie. El agente realiza las recomendaciones y cualquier búsqueda externa. El plugin no llama a servicios de IA.

## Instalar desde el catálogo de Jellyfin

1. Instala y activa [File Transformation](https://github.com/IAmParadox27/jellyfin-plugin-file-transformation) para que aparezca la sección del perfil. Probado con la versión 3.0.3.0.
2. En **Panel de control → Plugins → Repositorios**, añade un repositorio llamado **Personal AI** con esta URL.

   ```text
   https://raw.githubusercontent.com/Kyuuso/jellyfin-plugin-personal-ai/main/manifest.json
   ```

3. En **Catálogo**, busca **Personal AI**, instala la versión compatible y reinicia Jellyfin. Recarga la web sin caché.
4. Conserva el repositorio para recibir nuevas versiones mediante el actualizador de Jellyfin. La URL del manifiesto se mantiene entre versiones.

## Conectar un agente

1. Abre Jellyfin Web desde la dirección HTTPS que utilizará el agente. Entra en **Menú de usuario → Perfil → Integraciones de IA**.
2. Escribe el nombre del agente, marca los permisos deseados y pulsa **Crear clave**. No hay permisos preseleccionados.
3. Usa **Copiar conexión**. Configura el agente con la URL de `GET /AI/Context` y la cabecera `X-AI-Key`. Guarda la clave como secreto en el agente. Evita ponerla en la URL o en conversaciones. La dirección privada del NAS solo sirve desde una red con acceso a él.
4. Pulsa **Ocultar clave**. Si la pierdes, revócala y crea otra. **Revocar** impide futuras consultas, pero no borra los datos ya guardados por el agente.

Se admiten hasta 10 claves por cuenta. Las cuentas limitadas a una lista de dispositivos no pueden crear ni usar claves de agente. Se comprueban el horario parental, la desactivación de la cuenta y las restricciones de acceso remoto en cada consulta.

## Consultas de lectura

Todas usan `GET` y la cabecera `X-AI-Key`. La identidad se resuelve en el servidor. No se admite un identificador de usuario en las consultas. Los agentes necesitan admitir peticiones HTTP con cabeceras personalizadas.

| Ruta | Respuesta |
| --- | --- |
| `/AI/Context` | Resumen de las secciones autorizadas, con episodios agrupados por serie en cada página. |
| `/AI/History` | Películas y episodios marcados como vistos y la fecha de última reproducción disponible. No es un registro de cada sesión. |
| `/AI/Progress` | Contenido en curso y porcentaje visto. |
| `/AI/Favorites` | Películas, episodios y series favoritos. |
| `/AI/Library` | Películas y series accesibles, sin el estado de reproducción. |
| `/AI/Profile` | Géneros por número de títulos distintos de la página de historial, favoritos y progreso autorizados. |
| `/AI/Stats` | Totales de películas y episodios marcados como vistos, sin identificar los títulos. |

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
node --check src/Web/profile.js
```

La prueba opcional `python -I tests/isolated_server.py` requiere una instancia desechable y vacía de Jellyfin 12.4 en el puerto de bucle local 19546 con el plugin cargado, `.work/` y dos vídeos ficticios de diez minutos en `/media/Visible/Example (2023).mp4` y `/media/Private/Secret (2024).mp4`. Crea usuarios y bibliotecas de prueba. Nunca debe apuntar a un servidor real.

## Publicar una actualización

Incrementa la versión de cuatro componentes en el proyecto y en `meta.json`. Ejecuta `./package.ps1 -Changelog "Cambios de la versión"` con PowerShell 7.5 o superior. El script compila, prueba y crea el ZIP y el manifiesto actualizado. Publica el ZIP sin modificar en la release de GitHub con la etiqueta indicada. Comprueba la descarga antes de subir `manifest.json` a la rama `main`. Conserva las versiones anteriores para clientes compatibles.
