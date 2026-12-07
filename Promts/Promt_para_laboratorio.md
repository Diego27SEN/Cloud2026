Vamos a implementar y verificar completo el Laboratorio 08 (Core Loop Autoritativo en el Servidor) usando unityMCP y la terminal. Haz todo paso a paso sin detenerte hasta validar en vivo:

1. **Limpieza del Lab 07 en la escena**:
   - En `Assets/Scenes/MainFlow.unity` (sobre `GameBootstrap`), desactiva o quita `Lab07Pruebas` (`ejecutarPruebasReales = false`) para que no interfiera con las pruebas del Lab 08.

2. **Remote Config (`rivales_npc`)**:
   - Localiza la plantilla `S08-rivales-npc.rc` en el repositorio/kit del curso.
   - Ejecuta `ugs deploy S08-rivales-npc.rc --dry-run` y luego `ugs deploy S08-rivales-npc.rc` en el entorno `production` del proyecto `Cloud2026` para crear la llave `rivales_npc`. (Si sale 403 por permisos, avísame para agregar el rol `Remote Config Admin`).

3. **Módulo Cloud Code (`Tienda/Project/Combate.cs`)**:
   - Localiza los archivos del kit del Lab 08 (`recursos/cloudcode/Tienda/` o equivalente en el repo) e integra `Combate.cs` (y sus pruebas unitarias si vienen en el kit) dentro de `Tienda/`.
   - Verifica que implemente `[CloudCodeFunction("ResolverCombate")]`, `[CloudCodeFunction("RepetirCombate")]` y `[CloudCodeFunction("LeerEstado")]`, leyendo `tabla_heroes` y `rivales_npc` de Remote Config (token jugador) e `inventario`/`saldos`/`progreso`/`ultimo_combate` de Cloud Save `Protected` (token de servicio), con `Simular(propio, rival, semilla)` determinista (`new Random(semilla)`, `OrderByDescending` por velocidad, tope de 100 turnos) y guardado atómico con `SetProtectedItemBatchAsync` y Write Locks.
   - Ejecuta `dotnet build Tienda.sln -c Release` y `dotnet test` (verificando que pasen las 7 pruebas unitarias sin nube).
   - Despliega el módulo actualizado con `ugs deploy Tienda.sln` y confirma con `ugs cloud-code modules get Tienda` que estén activos los 5 endpoints (`ComprarHeroe`, `HoraDelServidor`, `LeerEstado`, `RepetirCombate`, `ResolverCombate`).

4. **Cliente reproductor (`ReproductorCombate`) y verificación en vivo (Pasos 7, 8 y 9)**:
   - Integra o verifica `ReproductorCombate` en `Assets/Scripts/` para invocar `ResolverCombate`, reproducir el `BattleLog` cada 0.6s mediante eventos (`AccionReproducida`, `CombateTerminado`) y ejecutar `RepetirCombate` comparando `MismoBattleLog`.
   - Crea un script de verificación `Lab08Pruebas.cs` en `MainFlow` y ejecútalo en Play Mode contra `production` registrando en la consola de Unity con prefijo `[L08]`:
     a) Combate con inventario vacío -> rechazado.
     b) Compra de `HEROE_GUERRERO` (si no está en inventario) y combate `ResolverCombate(["HEROE_GUERRERO"], "bandidos")` -> victoria, battle log, recompensa en `Protected` (`saldos`, `progreso`, `ultimo_combate`).
     c) Determinismo: llamar `RepetirCombate` y verificar `MismoBattleLog == true` (`Repetida = true`, sin doble premio).
     d) Reproducción visual por eventos en cliente (`AccionReproducida` y `CombateTerminado`).
     e) Combate contra `guardia_real` (derrota esperada).
     f) Las 5 pruebas antitrampa del Paso 9:
        1. Enviar `dano=9999`, `victoria=true` y `semilla` ajena -> servidor los ignora y usa su propia semilla.
        2. Enviar `HEROE_COLOSO` sin tenerlo -> rechazado.
        3. Enviar `HEROE_GUERRERO` duplicado teniendo solo 1 -> rechazado.
        4. Enviar 4 héroes -> rechazado.
        5. Enviar rival inexistente `"dragon"` -> rechazado.

Al terminar, muéstrame la salida de `ugs deploy`, `dotnet test`, `ugs cloud-code modules get Tienda` y los logs `[L08]` de la consola de Unity.
