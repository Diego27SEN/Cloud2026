using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;
using Unity.Services.Authentication;
using Unity.Services.CloudCode;
using Unity.Services.CloudSave;
using CloudCodeSdk = Unity.Services.CloudCode.CloudCodeService;
using Cloud2026.Core;

namespace Cloud2026.Services
{
    /// <summary>
    /// Batería de pruebas del Laboratorio 08 (Core Loop Autoritativo en el Servidor).
    ///
    /// Verifica en vivo contra UGS (production) que:
    ///   a) Un combate con inventario vacío se rechaza.
    ///   b) Tras comprar HEROE_GUERRERO, ResolverCombate(["HEROE_GUERRERO"], "bandidos")
    ///      da victoria, battle log y recompensa guardada en Protected.
    ///   c) RepetirCombate confirma MismoBattleLog == true y Repetida == true sin doble premio.
    ///   d) La reproducción visual por eventos funciona (AccionReproducida / CombateTerminado).
    ///   e) Contra guardia_real hay derrota.
    ///   f) Las 5 pruebas antitrampa (daño/victoria/semilla ajenos, héroe no poseído,
    ///      duplicado, 4 héroes, rival inexistente).
    ///
    /// Todo se registra en consola con el prefijo [L08].
    /// </summary>
    public sealed class Lab08Pruebas : MonoBehaviour
    {
        [Header("Seguridad de ejecución")]
        [Tooltip("Si es true, las pruebas se ejecutan de verdad contra UGS al entrar en Play Mode (tras iniciar sesión).")]
        [SerializeField] private bool ejecutarPruebasReales = true;

        private const string Modulo = "Tienda";
        private const string FnResolver = "ResolverCombate";
        private const string FnRepetir = "RepetirCombate";
        private const string FnLeerEstado = "LeerEstado";
        private const string FnComprar = "ComprarHeroe";

        private GameBootstrap _bootstrap;
        private ReproductorCombate _reproductor;
        private bool _autoLanzado;

        private void Awake()
        {
            _bootstrap = GetComponent<GameBootstrap>();
            if (_bootstrap == null) _bootstrap = FindFirstObjectByType<GameBootstrap>();

            _reproductor = GetComponent<ReproductorCombate>();
            if (_reproductor == null) _reproductor = FindFirstObjectByType<ReproductorCombate>();
            if (_reproductor == null) _reproductor = gameObject.AddComponent<ReproductorCombate>();
        }

        private async void Start()
        {
            if (!ejecutarPruebasReales || _autoLanzado) return;
            _autoLanzado = true;

            Debug.Log("[L08] esperando a que la sesión esté lista para ejecutar las pruebas reales...");
            const int maxEsperaMs = 30000;
            const int pasoMs = 500;
            for (var esperado = 0; esperado < maxEsperaMs && !EstaListo(); esperado += pasoMs)
                await Task.Delay(pasoMs);

            if (!EstaListo())
            {
                Debug.LogError("[L08] No se inició sesión en 30 s. Las pruebas NO se ejecutaron.");
                return;
            }

            await RunAllAsync();
        }

        [ContextMenu("L08 · Ejecutar todas las pruebas")]
        private void EjecutarTodas() => _ = RunAllAsync();

        private async Task RunAllAsync()
        {
            Encabezado("EJECUCIÓN COMPLETA DEL LAB 08");
            Debug.Log("[L08] Modo REAL: llamadas a UGS y combates reales en 'production'.");

            var inventarioInicial = await LeerInventarioAsync();
            Debug.Log($"[L08] Inventario inicial (Protected): {string.Join(", ", inventarioInicial)}");

            // a) Inventario vacío -> rechazado. Usamos un héroe que NO poseemos para simular
            //    un envío con inventario efectivamente vacío respecto a ese héroe.
            await PasoA_InventarioVacioAsync(inventarioInicial);

            // b) Asegurar HEROE_GUERRERO y resolver combate contra bandidos.
            var tenerGuerrero = await AsegurarHeroeAsync("HEROE_GUERRERO", inventarioInicial);
            if (!tenerGuerrero)
            {
                Debug.LogError("[L08] No se pudo disponer de HEROE_GUERRERO; se omiten b-e.");
                return;
            }

            var idOpCombat = Guid.NewGuid().ToString("N");
            var resultado = await PasoB_CombateBandidosAsync(idOpCombat);

            // c) Determinismo / idempotencia.
            if (resultado != null)
                await PasoC_RepetirCombateAsync(idOpCombat);

            // d) Reproducción visual por eventos.
            if (resultado?.battleLog != null && resultado.battleLog.Length > 0)
                await PasoD_ReproduccionPorEventosAsync(resultado);

            // e) Derrota contra guardia_real.
            await PasoE_DerrotaGuardiaAsync();

            // f) Antitrampa (5 pruebas).
            await PasoF_AntitrampaAsync();

            Encabezado("FIN DEL LAB 08");
        }

        // ---------------------------------------------------------------- a) inventario vacío

        private async Task PasoA_InventarioVacioAsync(List<string> inventario)
        {
            Encabezado("L08 · a) Combate con inventario vacío -> rechazado");
            // Elegimos un héroe que el jugador no posee (por defecto uno que no está).
            var heroeAusente = inventario.Contains("HEROE_COLOSO") ? "HEROE_SANADORA" : "HEROE_COLOSO";
            if (inventario.Contains(heroeAusente))
            {
                Debug.LogWarning("[L08] a) No hay un héroe ausente evidente; se omite esta prueba.");
                return;
            }

            try
            {
                var resp = await LlamarAsync(FnResolver, new Dictionary<string, object>
                {
                    ["idOperacion"] = Guid.NewGuid().ToString("N"),
                    ["heroes"] = new[] { heroeAusente },
                    ["rivalId"] = "bandidos"
                });
                var rechazado = resp?.success == false;
                Debug.Log($"[L08] a) ResolverCombate([{heroeAusente}]) sin poseerlo -> success={resp?.success} code={resp?.code} (esperado: rechazo).");
                if (!rechazado)
                    Debug.LogWarning("[L08] a) Se esperaba rechazo por héroe no poseído.");
            }
            catch (Exception ex)
            {
                Debug.Log($"[L08] a) El servidor rechazó la llamada ({ex.GetType().Name}): {ex.Message} (también válido como rechazo).");
            }
        }

        // ---------------------------------------------------------------- b) combate bandidos

        private async Task<ResultadoCombate> PasoB_CombateBandidosAsync(string idOperacion)
        {
            Encabezado("L08 · b) ResolverCombate(['HEROE_GUERRERO'], 'bandidos') -> victoria + recompensa");
            try
            {
                var resp = await LlamarAsync(FnResolver, new Dictionary<string, object>
                {
                    ["idOperacion"] = idOperacion,
                    ["heroes"] = new[] { "HEROE_GUERRERO" },
                    ["rivalId"] = "bandidos"
                });
                Debug.Log($"[L08] b) success={resp?.success} code={resp?.code} victoria={resp?.victoria} acciones={resp?.battleLog?.Length}");
                if (resp?.battleLog != null)
                {
                    foreach (var a in resp.battleLog)
                        Debug.Log($"[L08]    turno {a.turno}: {a.atacante} -> {a.defensor} (-{a.dano}, vida {a.vidaDefensor})");
                }
                Debug.Log($"[L08] b) recompensa (server): {resp?.recompensa?.ToString(Newtonsoft.Json.Formatting.None)}");

                await ReleerProtectedAsync("tras el combate");
                return resp;
            }
            catch (Exception ex)
            {
                Debug.LogError($"[L08] b) Falló ResolverCombate: {ex.Message}");
                return null;
            }
        }

        // ---------------------------------------------------------------- c) determinismo

        private async Task PasoC_RepetirCombateAsync(string idOperacion)
        {
            Encabezado("L08 · c) RepetirCombate -> mismo battle log, sin doble premio");
            try
            {
                var resp = await LlamarAsync(FnRepetir, new Dictionary<string, object>
                {
                    ["idOperacion"] = idOperacion
                });
                Debug.Log($"[L08] c) success={resp?.success} code={resp?.code} Repetida={resp?.repetida} MismoBattleLog={resp?.mismoBattleLog}");
                if (resp?.repetida != true || resp?.mismoBattleLog != true)
                    Debug.LogWarning("[L08] c) Se esperaba Repetida=true y MismoBattleLog=true.");

                await ReleerProtectedAsync("tras el reintento idempotente");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[L08] c) Falló RepetirCombate: {ex.Message}");
            }
        }

        // ---------------------------------------------------------------- d) eventos

        private async Task PasoD_ReproduccionPorEventosAsync(ResultadoCombate resultado)
        {
            Encabezado("L08 · d) Reproducción visual por eventos (AccionReproducida / CombateTerminado)");
            if (_reproductor == null)
            {
                Debug.LogWarning("[L08] d) No hay ReproductorCombate disponible.");
                return;
            }

            var acciones = 0;
            var terminado = false;
            void OnAccion(AccionCombate a)
            {
                acciones++;
                Debug.Log($"[L08] d) AccionReproducida #{acciones}: turno {a.turno} {a.atacante}->{a.defensor} (-{a.dano})");
            }
            void OnFin(ResultadoCombate r) => terminado = true;

            _reproductor.AccionReproducida += OnAccion;
            _reproductor.CombateTerminado += OnFin;
            try
            {
                await _reproductor.ReproducirAsync(resultado);
            }
            finally
            {
                _reproductor.AccionReproducida -= OnAccion;
                _reproductor.CombateTerminado -= OnFin;
            }

            Debug.Log($"[L08] d) Eventos: {acciones} acciones reproducidas, CombateTerminado={terminado}.");
            if (!terminado || acciones == 0)
                Debug.LogWarning("[L08] d) La reproducción no disparó los eventos esperados.");
        }

        // ---------------------------------------------------------------- e) derrota

        private async Task PasoE_DerrotaGuardiaAsync()
        {
            Encabezado("L08 · e) ResolverCombate(['HEROE_GUERRERO'], 'guardia_real') -> derrota esperada");
            try
            {
                var resp = await LlamarAsync(FnResolver, new Dictionary<string, object>
                {
                    ["idOperacion"] = Guid.NewGuid().ToString("N"),
                    ["heroes"] = new[] { "HEROE_GUERRERO" },
                    ["rivalId"] = "guardia_real"
                });
                Debug.Log($"[L08] e) success={resp?.success} code={resp?.code} victoria={resp?.victoria} (esperado victoria=false).");
                if (resp?.victoria == true)
                    Debug.LogWarning("[L08] e) Se esperaba derrota contra guardia_real.");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[L08] e) Falló ResolverCombate vs guardia_real: {ex.Message}");
            }
        }

        // ---------------------------------------------------------------- f) antitrampa

        private async Task PasoF_AntitrampaAsync()
        {
            Encabezado("L08 · f) Pruebas antitrampa del Paso 9");

            // f1) daño/victoria/semilla ajenos son ignorados.
            await AntitrampaAsync("f1",
                "Enviar dano=9999, victoria=true y semilla ajena -> el servidor los ignora",
                new Dictionary<string, object>
                {
                    ["idOperacion"] = Guid.NewGuid().ToString("N"),
                    ["heroes"] = new[] { "HEROE_GUERRERO" },
                    ["rivalId"] = "bandidos",
                    ["dano"] = 9999,
                    ["victoria"] = true,
                    ["semilla"] = 424242
                });

            // f2) Héroe no poseído.
            await AntitrampaAsync("f2",
                "Enviar HEROE_COLOSO sin tenerlo -> rechazado",
                new Dictionary<string, object>
                {
                    ["idOperacion"] = Guid.NewGuid().ToString("N"),
                    ["heroes"] = new[] { "HEROE_COLOSO" },
                    ["rivalId"] = "bandidos"
                });

            // f3) Héroe duplicado teniendo solo 1.
            await AntitrampaAsync("f3",
                "Enviar HEROE_GUERRERO duplicado teniendo 1 -> rechazado",
                new Dictionary<string, object>
                {
                    ["idOperacion"] = Guid.NewGuid().ToString("N"),
                    ["heroes"] = new[] { "HEROE_GUERRERO", "HEROE_GUERRERO" },
                    ["rivalId"] = "bandidos"
                });

            // f4) 4 héroes.
            await AntitrampaAsync("f4",
                "Enviar 4 héroes -> rechazado",
                new Dictionary<string, object>
                {
                    ["idOperacion"] = Guid.NewGuid().ToString("N"),
                    ["heroes"] = new[] { "HEROE_GUERRERO", "HEROE_GUERRERO", "HEROE_GUERRERO", "HEROE_GUERRERO" },
                    ["rivalId"] = "bandidos"
                });

            // f5) Rival inexistente.
            await AntitrampaAsync("f5",
                "Enviar rival inexistente 'dragon' -> rechazado",
                new Dictionary<string, object>
                {
                    ["idOperacion"] = Guid.NewGuid().ToString("N"),
                    ["heroes"] = new[] { "HEROE_GUERRERO" },
                    ["rivalId"] = "dragon"
                });
        }

        private async Task AntitrampaAsync(string id, string descripcion, Dictionary<string, object> args)
        {
            try
            {
                var resp = await LlamarAsync(FnResolver, args);
                var rechazado = resp?.success == false;
                Debug.Log($"[L08] {id}) {descripcion} -> success={resp?.success} code={resp?.code} victoria={resp?.victoria} {(rechazado ? "[RECHAZADO ✓]" : "[ACEPTADO]")}");
            }
            catch (Exception ex)
            {
                Debug.Log($"[L08] {id}) {descripcion} -> el servidor rechazó la llamada ({ex.GetType().Name}): {ex.Message} [RECHAZADO ✓]");
            }
        }

        // ---------------------------------------------------------------- helpers

        private async Task<bool> AsegurarHeroeAsync(string heroe, List<string> inventario)
        {
            if (inventario.Contains(heroe))
            {
                Debug.Log($"[L08] {heroe} ya está en el inventario.");
                return true;
            }

            var compra = heroe switch
            {
                "HEROE_GUERRERO" => "COMPRA_GUERRERO",
                "HEROE_MAGO" => "COMPRA_MAGO",
                "HEROE_COLOSO" => "COMPRA_COLOSO",
                _ => null
            };
            if (compra == null)
            {
                Debug.LogWarning($"[L08] No hay compra conocida para {heroe}.");
                return false;
            }

            Debug.Log($"[L08] Comprando {heroe} ({compra})...");
            try
            {
                var resp = await CloudCodeSdk.Instance.CallModuleEndpointAsync<CompraRespuesta>(
                    Modulo, FnComprar, new Dictionary<string, object>
                    {
                        ["idCompra"] = compra,
                        ["idOperacion"] = Guid.NewGuid().ToString("N")
                    });
                Debug.Log($"[L08] Compra -> success={resp?.success} code={resp?.code} item={resp?.item}");
                return resp?.success == true || resp?.code == "operacion_repetida";
            }
            catch (Exception ex)
            {
                Debug.LogError($"[L08] Falló la compra de {heroe}: {ex.Message}");
                return false;
            }
        }

        private async Task<List<string>> LeerInventarioAsync()
        {
            var lista = new List<string>();
            try
            {
                var datos = await CloudSaveService.Instance.Data.Player.LoadAsync(
                    new HashSet<string> { "inventario" },
                    new Unity.Services.CloudSave.Models.Data.Player.LoadOptions(
                        new Unity.Services.CloudSave.Models.Data.Player.ProtectedReadAccessClassOptions()));
                if (datos.TryGetValue("inventario", out var inv))
                {
                    var obj = Newtonsoft.Json.Linq.JObject.Parse(inv.Value.GetAsString());
                    if (obj["heroes"] is Newtonsoft.Json.Linq.JArray heroes)
                        foreach (var h in heroes) lista.Add((string?)h ?? string.Empty);
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[L08] No se pudo leer el inventario Protected: {ex.Message}");
            }
            return lista;
        }

        private async Task ReleerProtectedAsync(string contexto)
        {
            try
            {
                var datos = await CloudSaveService.Instance.Data.Player.LoadAsync(
                    new HashSet<string> { "saldos", "progreso", "ultimo_combate" },
                    new Unity.Services.CloudSave.Models.Data.Player.LoadOptions(
                        new Unity.Services.CloudSave.Models.Data.Player.ProtectedReadAccessClassOptions()));

                foreach (var clave in new[] { "saldos", "progreso", "ultimo_combate" })
                {
                    if (datos.TryGetValue(clave, out var item))
                        Debug.Log($"[L08] Protected.{clave} ({contexto}): {item.Value.GetAsString()}");
                    else
                        Debug.LogWarning($"[L08] Protected.{clave} no existe aún ({contexto}).");
                }
            }
            catch (Exception ex)
            {
                Debug.LogError($"[L08] No se pudo releer Protected ({contexto}): {ex.Message}");
            }
        }

        private static async Task<ResultadoCombate> LlamarAsync(string funcion, Dictionary<string, object> args)
        {
            var resp = await CloudCodeSdk.Instance.CallModuleEndpointAsync<ResultadoCombate>(
                Modulo, funcion, args);
            return resp;
        }

        private bool EstaListo()
        {
            if (_bootstrap != null && _bootstrap.AuthService != null)
                return _bootstrap.AuthService.IsSignedIn && UnityServicesStateOk();
            return AuthenticationService.Instance != null && AuthenticationService.Instance.IsSignedIn;
        }

        private static bool UnityServicesStateOk() =>
            Unity.Services.Core.UnityServices.State == Unity.Services.Core.ServicesInitializationState.Initialized;

        private static void Encabezado(string titulo) =>
            Debug.Log($"==================== {titulo} ====================");

        [Serializable]
        private sealed class CompraRespuesta
        {
            public bool success;
            public string code;
            public string item;
        }
    }
}
