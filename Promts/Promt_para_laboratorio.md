Implementa y verifica en vivo el Laboratorio 10 (Backend de Progresión y Entrega Segura de Recompensas) partiendo de nuestro proyecto actual, siguiendo exactamente la guía GLAB-S10:

1. Preparación de escena:
   - En Assets/Scenes/MainFlow.unity, desactiva Lab09Pruebas (y Lab08Pruebas si sigue activo) para que no interfieran con las pruebas del Lab 10.

2. Configuración remota de progresión (CLI + Remote Config):
   - Crea Assets/UGS/RemoteConfig/S10-progresion.rc con la llave JSON `progresion` y sus cuatro bloques:
     * `experiencia`: { "victoria": 50, "derrota": 15, "porTurno": 1, "topeTurnos": 20, "caidosGanan": false }
     * `niveles`: { "maximo": 10, "costoBase": 100, "bonoPorNivel": 0.05 }
     * `botin`: { "tiradas": 1, "premios": [ { "id": "NADA", "tipo": "objeto", "cantidad": 0, "peso": 40 }, { "id": "CAJA_BASICA", "tipo": "objeto", "cantidad": 1, "peso": 40 }, { "id": "GEMAS", "tipo": "moneda", "cantidad": 5, "peso": 20 } ] }
     * `nodos`: define el árbol de talentos con `TALENTO_ATAQUE_1` ("Ataque I", costo 100 ORO, nivelMinimo 1, requiere []), `TALENTO_ATAQUE_2` ("Ataque II", costo 300 ORO, nivelMinimo 2, requiere ["TALENTO_ATAQUE_1"]), `TALENTO_DEFENSA_1` ("Defensa I", costo 100 ORO, nivelMinimo 1, requiere []) y `TALENTO_MAESTRIA` ("Maestría", costo 500 ORO, nivelMinimo 3, requiere ["TALENTO_ATAQUE_2", "TALENTO_DEFENSA_1"]).
   - Ejecuta `ugs deploy S10-progresion.rc --dry-run` y luego `ugs deploy S10-progresion.rc` para publicarla en `production`.

3. Backend Cloud Code en Tienda/Project/:
   - Convierte `Combate` en `partial class` y crea `Tienda/Project/Progresion.cs` implementando:
     * `ReglasProgresion.ExperienciaDelCombate(cfg, victoria, turnos)`: base (victoria o derrota) + `porTurno * Math.Min(turnos, topeTurnos)`. Si `caidosGanan == false`, los héroes con `VidaFinalPropio[i] <= 0` no ganan XP; la cuenta siempre gana XP.
     * `ReglasProgresion.Aplicar(niveles, nivel, experiencia, ganada)`: bucle `while (nivel < niveles.Maximo && total >= CostoParaSubir(niveles, nivel))` donde el costo es `costoBase * n * n`, conservando el sobrante y descartando XP si alcanza el nivel máximo.
     * Aplicación del `bonoPorNivel` (+5 % por cada nivel sobre nivel 1) a las estadísticas base leídas de `tabla_heroes` al armar el equipo propio y rival.
     * `ReglasProgresion.TirarBotin(botin, semilla)`: usa `new Random(semilla ^ 0x5EED)` solo si hubo victoria; si `cantidad == 0` ("NADA") no entrega ítem/moneda.
     * Función `[CloudCodeFunction("DesbloquearNodo")]` que recibe `(IExecutionContext context, string idNodo)`: valida en `progresion` y en el estado `Protected` que el nodo exista, no esté ya desbloqueado, cumpla prerrequisitos (`requiere`), nivel de cuenta mínimo y saldo suficiente; descuenta el costo, agrega el nodo a `progreso.Desbloqueos` y guarda en `Protected`.
   - Actualiza `ResolverCombate(equipo, idRival, idOperacion)` en `Tienda/Project/Combate.cs`:
     * Idempotencia por `idOperacion` (guardando los últimos 20 IDs en `operaciones`): si `idOperacion` ya existe en `operaciones`, devuelve `Repetida = true` con el mismo resultado (reconstruido desde `ultimo_combate` si fue la última pelea) sin volver a premiar, dar XP ni escribir en Cloud Save.
     * En una pelea nueva, calcula XP, sube niveles en bucle de héroes supervivientes y de la cuenta (`perfil`), tira botín con la semilla, registra `idOperacion` en `operaciones` y guarda las **6 llaves `Protected`** (`saldos`, `inventario`, `progreso`, `perfil`, `operaciones`, `ultimo_combate`) en una sola llamada `SetProtectedItemBatchAsync` con sus write locks.
   - Agrega las 13 pruebas unitarias nuevas de progresión en `Tienda/TestProject/UnitTest.cs` (20 pruebas totales), ejecuta `dotnet build` y `dotnet test` (20/20 superadas), despliega con `ugs deploy Tienda.sln` y verifica los 7 endpoints con `ugs cloud-code modules get Tienda`.

4. Cliente Unity (Assets/Scripts/Services/):
   - Actualiza `ReproductorCombate.cs` con `NuevaOperacion()` (GUID) y envío de `idOperacion` en `PelearAsync`.
   - Crea `ProgresionCliente.cs` con `RefrescarAsync()` (leyendo `perfil`, `progreso` e `inventario` desde `Protected`) y `DesbloquearNodoAsync(string idNodo)`.
   - Crea `Lab10Pruebas.cs` (logs con prefijo `[L10]`) y añádelo a `GameBootstrap` en `MainFlow.unity` para ejecutar en Play Mode contra `production`:
     a) Usar un perfil de prueba limpio (o nuevo perfil `lab10_a`) con `HEROE_GUERRERO` nivel 1 y saldo inicial, e imprimir estado **ANTES** (`cuenta nivel 1 (0 xp)`, `guerrero n1 0xp`, objetos, nodos).
     b) Ejecutar Combate 1 contra `bandidos` con un `idOperacion` -> verificar victoria, XP ganada y botín.
     c) Reintentar Combate 1 con el **mismo `idOperacion`** -> verificar `Repetida = True`, mismo battle log, misma XP/botín y saldo sin cambio.
     d) Ejecutar Combate 2 y Combate 3 contra `bandidos` -> verificar subida de nivel del héroe y de la cuenta (`1 -> 2`) y obtención de botín.
     e) Trampa 1: intentar enviar parámetros falsos (`experiencia=99999`, `nivel=10`, `victoria=true`) en la llamada de combate -> el servidor los ignora y calcula XP normal.
     f) Flujo de nodos: `DesbloquearNodo("TALENTO_ATAQUE_2")` (rechazado por faltar `TALENTO_ATAQUE_1`), `DesbloquearNodo("TALENTO_MAESTRIA")` (rechazado por prerrequisitos), `DesbloquearNodo("TALENTO_ATAQUE_1")` (hecho por 100 ORO), repetir `TALENTO_ATAQUE_1` (rechazado por ya estar desbloqueado), `DesbloquearNodo("TALENTO_ATAQUE_2")` (hecho por 300 ORO al ser nivel 2), y `DesbloquearNodo("NODO_QUE_NO_EXISTE")` (rechazado).
     g) Trampa 2: escribir nodos falsos en la clase `Default` de Cloud Save e intentar desbloquear `TALENTO_MAESTRIA` -> rechazado porque el servidor lee `Protected`.
     h) Imprimir estado **DESPUÉS** (`cuenta nivel 2`, `guerrero n2`, objetos, nodos desbloqueados y saldos).

5. Ejecuta `Lab10Pruebas` en Unity Play Mode contra `production` (si da 504 por arranque en frío, reintenta) y muéstrame los resultados de CLI, tests y logs `[L10]`.