Implementa y verifica en vivo el Laboratorio 12 (Automatización de Eventos y Campañas Calendarizadas) partiendo de nuestro proyecto actual del Lab 11, siguiendo exactamente la guía GLAB-S12:

1. Preparación de escena y archivos base de Remote Config:
   - En Assets/Scenes/MainFlow.unity, desactiva Lab11Pruebas (y Lab08Pruebas/Lab09Pruebas/Lab10Pruebas si siguen activos) para que no interfieran con el Lab 12.
   - Crea `Assets/UGS/RemoteConfig/S12-campana-evento.rc` con las dos llaves base apagadas:
     * `campana_evento`: `{"activo":false}`
     * `bonus_bienvenida`: `{"moneda":"ORO","cantidad":0}`
     Despliégalo a `production` con `ugs deploy S12-campana-evento.rc`.
   - Crea también la plantilla `Assets/UGS/RemoteConfig/S12-campana-evento-override.json` (no se despliega por CLI, se usará en el Game Override del Dashboard) con:
     `{"activo":true,"id":"festival_nube","nombre":"Festival de la Nube","inicioUtc":"2026-12-07T05:10:00Z","finUtc":"2026-12-07T05:17:00Z","multiplicadorDano":1.25,"descuentoTienda":0.3,"heroesEspeciales":["HEROE_MAGO"],"botinExclusivo":[{"id":"EMBLEMA_FESTIVAL","tipo":"objeto","cantidad":1,"peso":100}]}`

2. Backend Cloud Code en Tienda/Project/:
   - Crea `Tienda/Project/Evento.cs`:
     * Modelo `CampanaEvento` con propiedades: `Activo`, `Id`, `Nombre`, `InicioUtc`, `FinUtc`, `MultiplicadorDano`, `DescuentoTienda`, `HeroesEspeciales`, `BotinExclusivo`, y helper `FactorDano => Activo && MultiplicadorDano > 0 ? MultiplicadorDano : 1.0`.
     * Reglas puras:
       - `PrecioConDescuento(string item, long precioBase)`: si `!Activo || DescuentoTienda <= 0 || !HeroesEspeciales.Contains(item)` devuelve `precioBase`; si aplica, devuelve `(long)Math.Round(precioBase * (1.0 - Math.Min(1.0, DescuentoTienda)))`.
       - `BotinConEvento(ConfigBotin baseBotin)`: si `!Activo` o no hay `BotinExclusivo`, devuelve `baseBotin`; si está activo, devuelve una copia con los premios de `BotinExclusivo` sumados sin mutar la tabla base.
     * `CampanasEvento.EsNuevo(int nivelCuenta)` -> `nivelCuenta <= 1`.
     * `CampanasEvento.LeerAsync(api, context, playerId, esNuevo)`: consulta Remote Config usando `AssignSettingsAsync` (POST) pasando atributos de usuario `user["nuevo"] = esNuevo ? "true" : "false"`, deserializa `campana_evento` y `bonus_bienvenida`, y valida además que si `InicioUtc`/`FinUtc` están definidos y `DateTime.UtcNow` está fuera de ventana, `Activo` sea `false`.
     * Endpoint `[CloudCodeFunction("VistaEvento")]`: lee el estado protegido del jugador para saber `esNuevo`, consulta `CampanasEvento.LeerAsync`, calcula `SegundosRestantes` contra `DateTime.UtcNow` (reloj del servidor) y devuelve el estado de la campaña (activa/apagada, nombre, multiplicador, descuento, héroes especiales, segundos restantes) más `EsNuevo` y el `BonusBienvenida` disponible.
     * Endpoint `[CloudCodeFunction("ReclamarBonusBienvenida")]`: lee estado protegido (`perfil` y `saldos`), verifica que `EsNuevo(perfil.NivelCuenta)` sea `true` y que la bandera protegida `perfil.BonoBienvenida` sea `false` (si no, rechaza con mensaje claro); consulta `bonus_bienvenida` con `esNuevo = true`, acredita la moneda/cantidad en `saldos`, marca `perfil.BonoBienvenida = true`, guarda atómicamente con write locks y devuelve el nuevo saldo.
   - Actualiza `Tienda/Project/Combate.cs`:
     * Al inicio de `ResolverCombate`, lee `evento = await CampanasEvento.LeerAsync(...)`.
     * Antes de simular, escala el ataque de cada unidad del equipo propio: `unidad.Ataque = (int)Math.Round(unidad.Ataque * evento.FactorDano)` (así `ultimo_combate` guarda el equipo ya escalado y `RepetirCombate` reproduce exactamente el mismo combate).
     * Al tirar botín, usa `evento.BotinConEvento(cfg.Botin)`.
   - Actualiza `Tienda/Project/ComprarHeroe.cs`:
     * Lee `evento` y cobra `precio = evento.PrecioConDescuento(compra.EntregaItem, compra.CuestaCantidad)` en lugar del precio base fijo.
   - Añade al menos 6 pruebas unitarias en `Tienda/TestProject/UnitTest.cs` (`FactorDano`, `PrecioConDescuento`, `BotinConEvento`, `EsNuevo`, etc.), ejecuta `dotnet test` (37/37 passed), despliega con `ugs deploy Tienda.sln` y verifica los **10 endpoints** con `ugs cloud-code modules get Tienda`.

3. Cliente Unity (Assets/Scripts/Services/):
   - Crea `EventoLiveOps.cs`:
     * `ActualizarAsync()` invoca `Tienda.VistaEvento`, guarda `instanteDeLaLectura = Time.realtimeSinceStartup` y dispara `EventoCambio` si cambió `HayEvento`.
     * `SegundosRestantesAhora()` calcula `Math.Max(0, Campana.SegundosRestantes - (long)(Time.realtimeSinceStartup - instanteDeLaLectura))` (sin usar el reloj del dispositivo).
     * `Contador()` formatea `SegundosRestantesAhora()` como `hh:mm:ss`.
     * `PrecioMostrado(string item, long precioBase)` calcula el precio visual descontado cuando hay evento activo.
     * Corrutina/bucle `Iniciar(float segundosEntreConsultas = 15f)` que consulta `ActualizarAsync()` periódicamente y loguea con `[L12] >>> CAMBIO: el evento APARECIÓ / DESAPARECIÓ` con hora UTC del servidor y hora local.
   - Crea `Lab12Pruebas.cs` (prefijo `[L12]` en todos los logs, con checkboxes en Inspector `ejecutarPruebasReales` y `monitorearVentanaCada15s`) y conéctalo a `GameBootstrap` en `MainFlow.unity`:
     a) Consultar `VistaEvento` y mostrar campaña activa/apagada, multiplicador, descuento, contador `hh:mm:ss` y bonus de bienvenida.
     b) Probar compra de `HEROE_MAGO` con descuento activo (`1200 -> 840 ORO`) vs héroe normal sin descuento.
     c) Ejecutar combate (`ResolverCombate`) comprobando el daño escalado (`×1.25`), menor cantidad de turnos, botín exclusivo (`EMBLEMA_FESTIVAL`) y repetición idéntica (`RepetirCombate`).
     d) Probar segmento de jugadores nuevos con 2 cuentas en paralelo: una cuenta nueva (`nivel <= 1`) reclama `+150 ORO` una vez y es rechazada en el segundo intento (`ya se reclamó`); una cuenta veterana (`nivel >= 2`) recibe `nuevo=False` (`bonus 0 ORO`) y es rechazada al intentar reclamar.
     e) Si `monitorearVentanaCada15s` está activo, mantener polling cada 15s mostrando la cuenta regresiva y detectando en vivo cuando el evento se enciende y se apaga sin reiniciar Play Mode.

4. Ejecuta `dotnet test` y `ugs deploy Tienda.sln`, compila Unity sin errores y avísame cuando esté todo desplegado para configurar los dos Game Overrides en el Dashboard y correr la verificación en vivo.