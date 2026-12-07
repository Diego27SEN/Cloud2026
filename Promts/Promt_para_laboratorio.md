Implementa y verifica en vivo el Laboratorio 11 (Implementación e Integración de Rankings en Tiempo Real) partiendo de nuestro proyecto actual, siguiendo exactamente la guía GLAB-S11:

1. Preparación de escena y paquete de Unity:
   - En Assets/Scenes/MainFlow.unity, desactiva Lab10Pruebas (y Lab08Pruebas/Lab09Pruebas si siguen activos) para que no interfieran con el Lab 11.
   - Verifica en Packages/manifest.json que esté instalado `com.unity.services.leaderboards` (versión 2.3.4 o compatible del Unity Registry).

2. Tabla de clasificación, configuración de temporada y políticas (CLI):
   - Verifica permisos ejecutando `ugs leaderboards list` (si falta el rol Leaderboards Admin en la cuenta de servicio, indícamelo).
   - Crea `Assets/UGS/Leaderboards/trofeos_dvsc.lb` (o en la ruta UGS del proyecto) con id `trofeos_dvsc`: `sortOrder: "desc"`, `updateType: "keepLatest"`, reinicio mensual (`schedule: "0 0 1 * *"`, `start` en una fecha futura como `"2027-01-01T05:00:00Z"`, `archive: true`) y `tieringConfig` por rango (`Oro` cutoff 2, `Plata` cutoff 9, `Bronce`). Despliégalo con `ugs deploy trofeos_dvsc.lb` y compruébalo con `ugs leaderboards get trofeos_dvsc`.
   - Crea `Assets/UGS/RemoteConfig/S11-temporada.rc` con la llave JSON `temporada` (nombre `"Temporada 1"`, tabla `"trofeos_dvsc"` y premios por nivel: `"Oro": "Corona de oro (+20 GEMAS)"`, `"Plata": "Cofre de plata (+10 GEMAS)"`, `"Bronce": "Bolsa de bronce (+100 ORO)"`) y despliégalo en `production` con `ugs deploy S11-temporada.rc`.
   - Crea `Assets/UGS/AccessControl/S11-politica-ranking.ac` con la política `DenyPlayerWriteLeaderboards` (`Effect: "Deny"`, `Action: ["Write"]`, `Principal: "Player"`, `Resource: "urn:ugs:leaderboards:/*"`) y `S11-quitar-politica.json` (`{"statementIDs":["DenyPlayerWriteLeaderboards"]}`). OJO: despliega `S11-politica-ranking.ac` solo DESPUÉS de probar el intento sin política (Paso 8), para evidenciar tanto el antes (aceptado) como el después (rechazado).

3. Backend Cloud Code en Tienda/Project/:
   - En `Tienda/Project/Progresion.cs`, añade `ReglasProgresion.CambioDeTrofeos(int trofeosActuales, bool victoria, int trofeosDelRival)`:
     * Si `victoria` es true, suma `trofeosDelRival`.
     * Si `victoria` es false, resta la mitad con suelo en cero: `-Math.Min(Math.Max(0, trofeosActuales), trofeosDelRival / 2)`.
   - Crea `Tienda/Project/Ranking.cs`:
     * `PublicarTrofeosAsync(context, playerId, trofeosTotales)`: publica el TOTAL de trofeos en `"trofeos_dvsc"` usando `_api.Leaderboards.AddLeaderboardPlayerScoreAsync(context, context.ServiceToken, Guid.Parse(context.ProjectId), "trofeos_dvsc", playerId, new AddLeaderboardScore(trofeosTotales, null, null))` y devuelve `r.Data.Rank + 1` (si falla, devuelve `0` sin abortar el combate).
     * Función `[CloudCodeFunction("VistaTemporada")]`: consulta el cierre (`nextReset`) mediante `HttpClient` al endpoint REST `GET https://leaderboards.services.api.unity.com/v1/projects/{projectId}/leaderboards/trofeos_dvsc/versions` (evitando el fallo de deserialización de `GetLeaderboardVersionsAsync` sin versiones archivadas), calcula `SegundosRestantes` contra `DateTime.UtcNow` (hora del servidor), obtiene puesto (`Rank + 1`), puntaje y `Tier` del jugador con `GetLeaderboardPlayerScoreAsync`, cruza el `Tier` con la llave `temporada` de Remote Config y devuelve puesto, trofeos, tier, premio, fecha de cierre y tiempo restante.
   - Actualiza `ResolverCombate` en `Tienda/Project/Combate.cs`:
     * Calcula `TrofeosCambio` con `ReglasProgresion.CambioDeTrofeos`, actualiza `estado.Progreso.Trofeos`, guarda el estado (`EscribirEstadoAsync`) y luego llama a `PublicarTrofeosAsync` con el total de trofeos guardando `resultado.PuestoEnRanking`.
   - Añade pruebas unitarias en `Tienda/TestProject/UnitTest.cs` (incluyendo una simulación de 10 000 combates aleatorios verificando que los trofeos nunca bajen de 0), ejecuta `dotnet build` y `dotnet test`, despliega con `ugs deploy Tienda.sln` y verifica los **8 endpoints** con `ugs cloud-code modules get Tienda`.

4. Cliente Unity (Assets/Scripts/Services/):
   - Crea `RankingCliente.cs` con:
     * `RefrescarTopAsync()` -> `LeaderboardsService.Instance.GetScoresAsync("trofeos_dvsc", new GetScoresOptions { Offset = 0, Limit = 10 })`.
     * `ObtenerPosicionPropiaAsync()` -> `LeaderboardsService.Instance.GetPlayerScoreAsync("trofeos_dvsc")` (manejando HTTP 404 como "sin clasificar").
     * `ObtenerVecinosAsync()` -> `LeaderboardsService.Instance.GetPlayerRangeAsync("trofeos_dvsc", new GetPlayerRangeOptions { RangeLimit = 5 })`.
     * `VistaTemporadaAsync()` -> invoca `Tienda.VistaTemporada`.
   - Crea `Lab11Pruebas.cs` (prefijo `[L11]` en todos los logs) y conéctalo a `GameBootstrap` en `MainFlow.unity` para ejecutar en Play Mode contra `production`:
     a) Autenticar 4 perfiles con nombre (`UpdatePlayerNameAsync` una sola vez si no tienen nombre): `Bruno`, `Carla`, `Dana` y `Ana`, asegurándoles `HEROE_GUERRERO` para pelear.
     b) Ejecutar combates secuenciales: Bruno gana 3 veces contra `bandidos` (5 -> 10 -> 15 trofeos), Carla gana 2 veces contra `bandidos` (5 -> 10 trofeos), Dana pierde contra `guardia_real` (0 -> 0 trofeos), Ana gana contra `bandidos` (+5 -> 5) y luego pierde contra `guardia_real` (-5 -> 0, demostrando el suelo en cero).
     c) Consultar y loguear las 3 vistas desde Ana: Top 10 (`Rank + 1`, nombre, score, tier), puesto propio y vecinos (`RangeLimit = 5`).
     d) Paso 8 (ANTES de la política): desde Ana, llamar directamente a `LeaderboardsService.Instance.AddPlayerScoreAsync("trofeos_dvsc", 9999)` -> comprobar que la tabla lo ACEPTA (puesto 1º con 9999) y llamar a `VistaTemporadaAsync()` mostrando puesto 1º, Oro, premio y cierre con hora del servidor.

5. Ejecución completa (Antes y Después de Access Control):
   - Ejecuta `Lab11Pruebas` en Unity Play Mode (sin la política) y captura los logs `[L11]`.
   - Luego despliega `ugs deploy S11-politica-ranking.ac` desde la terminal y vuelve a ejecutar `Lab11Pruebas` (o un método de verificación post-política) en Play Mode comprobando que `AddPlayerScoreAsync("trofeos_dvsc", 9999)` ahora es RECHAZADO con `"Access has been restricted"`, mientras que un nuevo combate de Ana (`ResolverCombate`) sí publica desde el servidor y sobrescribe el 9999 con su puntaje real (5 trofeos, puesto 3º).
   - Muéstrame ambas salidas completas (`[L11]` antes y después de la política).
   