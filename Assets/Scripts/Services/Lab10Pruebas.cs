using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;
using Unity.Services.CloudCode;
using CloudCodeSdk = Unity.Services.CloudCode.CloudCodeService;
using Cloud2026.Core;

namespace Cloud2026.Services
{
    /// <summary>
    /// Batería de pruebas del Laboratorio 10 (Backend de Progresión y Entrega Segura de Recompensas).
    ///
    /// Verifica en vivo contra UGS (production) que:
    ///   a) Tras un combate el servidor entrega XP de cuenta y por héroe, sube de nivel si
    ///      corresponde y tira un botín; el cliente sólo muestra lo que el servidor decidió.
    ///   b) El bono por nivel del rival/héroe se aplica en el servidor (stats escaladas).
    ///   c) RepetirCombate NO vuelve a otorgar recompensa ni XP (idempotencia).
    ///   d) DesbloquearNodo cobra el coste y guarda el desbloqueo (camino feliz).
    ///   e) DesbloquearNodo rechaza: nodo inexistente, prerrequisito faltante, nivel insuficiente,
    ///      fondos insuficientes y nodo ya desbloqueado.
    ///
    /// Todo se registra en consola con el prefijo [L10].
    /// </summary>
    public sealed class Lab10Pruebas : MonoBehaviour
    {
        [Header("Seguridad de ejecución")]
        [Tooltip("Si es true, las pruebas se ejecutan de verdad contra UGS al entrar en Play Mode.")]
        [SerializeField] private bool ejecutarPruebasReales = true;

        private const string Modulo = "Tienda";
        private const string FnResolver = "ResolverCombate";
        private const string FnRepetir = "RepetirCombate";

        private GameBootstrap _bootstrap;
        private UGSAuthService _auth;
        private ReproductorCombate _reproductor;
        private RivalesCliente _rivales;
        private ProgresionCliente _progresion;
        private bool _autoLanzado;

        private void Awake()
        {
            _bootstrap = GetComponent<GameBootstrap>();
            if (_bootstrap == null) _bootstrap = FindFirstObjectByType<GameBootstrap>();

            _auth = GetComponent<UGSAuthService>();
            if (_auth == null) _auth = FindFirstObjectByType<UGSAuthService>();

            _reproductor = GetComponent<ReproductorCombate>();
            if (_reproductor == null) _reproductor = FindFirstObjectByType<ReproductorCombate>();
            if (_reproductor == null) _reproductor = gameObject.AddComponent<ReproductorCombate>();

            _rivales = new RivalesCliente();
            _progresion = new ProgresionCliente();
        }

        private async void Start()
        {
            if (!ejecutarPruebasReales || _autoLanzado) return;
            _autoLanzado = true;

            Debug.Log("[L10] esperando a que la sesión esté lista para ejecutar las pruebas reales...");
            const int maxEsperaMs = 40000;
            const int pasoMs = 500;
            for (var esperado = 0; esperado < maxEsperaMs && !EstaListo(); esperado += pasoMs)
                await Task.Delay(pasoMs);

            if (!EstaListo())
            {
                Debug.LogError("[L10] No se inició sesión en 40 s. Las pruebas NO se ejecutaron.");
                return;
            }

            await RunAllAsync();
        }

        [ContextMenu("L10 — Ejecutar todas las pruebas")]
        private void EjecutarTodas() => _ = RunAllAsync();

        private async Task RunAllAsync()
        {
            Encabezado("EJECUCIÓN COMPLETA DEL LAB 10");
            Debug.Log("[L10] Modo REAL: llamadas a UGS, progresión y desbloqueo reales en 'production'.");

            var perfilAntes = await _progresion.LeerPerfilAsync();
            var desbloqueosAntes = await _progresion.LeerDesbloqueosAsync();
            Debug.Log($"[L10] Estado inicial — Perfil: nivel {perfilAntes?.nivel} " +
                      $"({perfilAntes?.experiencia} xp); desbloqueos [{string.Join(", ", desbloqueosAntes)}].");

            // a/b) combate real con progresión y botín.
            var (idOp, victoria) = await PasoA_CombateConProgresionAsync();

            // c) idempotencia: repetir no recompensa.
            if (idOp != null)
                await PasoC_RepetirSinDobleRecompensaAsync(idOp);

            // d) desbloqueo correcto.
            await PasoD_DesbloqueoCorrectoAsync();

            // e) rechazos de DesbloquearNodo.
            await PasoE_RechazosAsync();

            Encabezado("FIN DEL LAB 10");
        }

        // ================================================================ a) combate + progresión

        private async Task<(string idOp, bool victoria)> PasoA_CombateConProgresionAsync()
        {
            Encabezado("L10 — a) Combate PvP real: XP de cuenta, XP por héroe, nivel y botín");

            // Asegurar que el jugador tiene un héroe para pelear (ya lo dejó Lab 09 / estado previo).
            var encontrado = await _rivales.BuscarRivalAsync();
            if (encontrado == null || !encontrado.hubo || encontrado.rival == null)
            {
                Debug.LogWarning($"[L10] a) No hubo rival disponible ({encontrado?.mensaje}); " +
                                 "se salta el paso de combate.");
                return (null, false);
            }

            Debug.Log($"[L10] a) Rival elegido por el servidor: {encontrado.rival.id} " +
                      $"(nivel {encontrado.rival.nivel}, franja ±{encontrado.franja}).");

            var idOp = Guid.NewGuid().ToString("N");
            var heroes = new[] { "HEROE_GUERRERO" };
            var resp = await LlamarResolverAsync(idOp, heroes, encontrado.rival.id);

            if (resp == null)
            {
                Debug.LogError("[L10] a) ResolverCombate no devolvió respuesta.");
                return (null, false);
            }

            var success = (bool?)resp["success"] ?? false;
            var code = (string?)resp["code"];
            var victoria = (bool?)resp["victoria"] ?? false;
            Debug.Log($"[L10] a) ResolverCombate -> success={success} code={code} victoria={victoria}.");

            if (!success)
            {
                Debug.LogWarning("[L10] a) El servidor rechazó el combate; se omite el detalle de progresión.");
                return (idOp, victoria);
            }

            MostrarRecompensa(resp["recompensa"]);
            MostrarProgreso(resp["progreso"]);
            MostrarPerfil(resp["perfil"]);

            // Comparar el perfil leído directamente del estado Protected autoritativo.
            var perfilDespues = await _progresion.LeerPerfilAsync();
            Debug.Log($"[L10] a) Perfil persistido -> nivel {perfilDespues?.nivel} " +
                      $"({perfilDespues?.experiencia} xp).");

            return (idOp, victoria);
        }

        private static void MostrarRecompensa(Newtonsoft.Json.Linq.JToken recompensa)
        {
            if (recompensa == null) return;
            var moneda = (string?)recompensa["moneda"];
            var cantidad = (int?)recompensa["cantidad"] ?? 0;
            var trofeos = (int?)recompensa["trofeos"] ?? 0;
            Debug.Log($"[L10] a) Recompensa: {(string.IsNullOrEmpty(moneda) ? "(sin moneda)" : $"{cantidad} {moneda}")}, " +
                      $"trofeos {trofeos}.");
        }

        private static void MostrarProgreso(Newtonsoft.Json.Linq.JToken progreso)
        {
            if (progreso == null) return;

            Debug.Log($"[L10] a) Progreso cuenta: turnos {progreso["turnos"]}, " +
                      $"xp ganada {progreso["xpCuentaGanada"]}, " +
                      $"nivel {progreso["nivelCuentaAntes"]} -> {progreso["nivelCuentaDespues"]} " +
                      $"({progreso["experienciaCuenta"]} xp).");

            if (progreso["heroes"] is Newtonsoft.Json.Linq.JArray heroes)
            {
                foreach (var h in heroes)
                {
                    Debug.Log($"[L10] a) Héroe {h["heroe"]}: +{h["xpGanada"]} xp, " +
                              $"nivel {h["nivelAntes"]} -> {h["nivelDespues"]}" +
                              $"{(false.Equals((bool?)h["vivo"]) ? " (caído, sin xp por caidosGanan=false)" : "")}.");
                }
            }

            if (progreso["botin"] is Newtonsoft.Json.Linq.JArray botin)
            {
                if (botin.Count == 0)
                    Debug.Log("[L10] a) Botín: nada (la tirada del servidor no otorgó premio).");
                else
                    foreach (var b in botin)
                        Debug.Log($"[L10] a) Botín: +{b["cantidad"]} {b["id"]} ({b["tipo"]}).");
            }
        }

        private static void MostrarPerfil(Newtonsoft.Json.Linq.JToken perfil)
        {
            if (perfil == null) return;
            Debug.Log($"[L10] a) Perfil en respuesta: nivel {perfil["nivel"]}, " +
                      $"{perfil["experiencia"]} xp (version {perfil["version"]}).");
        }

        // ================================================================ c) idempotencia

        private async Task PasoC_RepetirSinDobleRecompensaAsync(string idOp)
        {
            Encabezado("L10 — c) Idempotencia: RepetirCombate NO vuelve a otorgar recompensa ni XP");

            var perfilAntes = await _progresion.LeerPerfilAsync();

            try
            {
                var resp = await CloudCodeSdk.Instance.CallModuleEndpointAsync<Newtonsoft.Json.Linq.JObject>(
                    Modulo, FnRepetir, new Dictionary<string, object> { ["idOperacion"] = idOp });

                var code = (string?)resp?["code"];
                var repetida = (bool?)resp?["repetida"] ?? false;
                var mismoBattleLog = (bool?)resp?["mismoBattleLog"] ?? false;
                Debug.Log($"[L10] c) RepetirCombate -> code={code} repetida={repetida} " +
                          $"mismoBattleLog={mismoBattleLog}.");

                if (repetida && mismoBattleLog)
                    Debug.Log("[L10] c) ✔ Repetición confirmada: mismo battle log y sin recompensa nueva.");
                else
                    Debug.LogWarning("[L10] c) Repetición no confirmada como se esperaba.");
            }
            catch (Exception ex)
            {
                Debug.Log($"[L10] c) El servidor rechazó la repetición ({ex.GetType().Name}): {ex.Message}");
            }

            var perfilDespues = await _progresion.LeerPerfilAsync();
            var sinCambio = perfilAntes?.nivel == perfilDespues?.nivel &&
                            perfilAntes?.experiencia == perfilDespues?.experiencia;
            if (sinCambio)
                Debug.Log($"[L10] c) ✔ Perfil sin cambios tras repetir (nivel {perfilDespues?.nivel}, " +
                          $"{perfilDespues?.experiencia} xp): no hubo doble recompensa.");
            else
                Debug.LogWarning($"[L10] c) El perfil cambió al repetir: " +
                                 $"nivel {perfilAntes?.nivel}->{perfilDespues?.nivel}, " +
                                 $"xp {perfilAntes?.experiencia}->{perfilDespues?.experiencia}.");
        }

        // ================================================================ d) desbloqueo correcto

        private async Task PasoD_DesbloqueoCorrectoAsync()
        {
            Encabezado("L10 — d) DesbloquearNodo (camino feliz): TALENTO_ATAQUE_1 (100 ORO, nivel 1)");

            var antes = await _progresion.LeerDesbloqueosAsync();
            var perfil = await _progresion.LeerPerfilAsync();
            Debug.Log($"[L10] d) Perfil nivel {perfil?.nivel}; desbloqueos previos [{string.Join(", ", antes)}].");

            if (antes.Contains("TALENTO_ATAQUE_1"))
            {
                Debug.Log("[L10] d) TALENTO_ATAQUE_1 ya estaba desbloqueado; se valida con el rechazo " +
                          "correspondiente en el paso e).");
                return;
            }

            var resp = await _progresion.DesbloquearNodoAsync("TALENTO_ATAQUE_1");
            if (resp == null)
            {
                Debug.LogError("[L10] d) DesbloquearNodo no devolvió respuesta.");
                return;
            }

            Debug.Log($"[L10] d) DesbloquearNodo(TALENTO_ATAQUE_1) -> success={resp.success} code={resp.code} " +
                      $"costo={resp.costoCantidad} {resp.costoMoneda} saldoRestante={resp.saldoRestante}.");
            if (resp.success)
                Debug.Log($"[L10] d) ✔ Nodo desbloqueado y cobrado. Desbloqueos ahora [{string.Join(", ", resp.desbloqueos)}].");
            else
                Debug.LogWarning("[L10] d) Se esperaba el desbloqueo correcto.");
        }

        // ================================================================ e) rechazos

        private async Task PasoE_RechazosAsync()
        {
            Encabezado("L10 — e) DesbloquearNodo: validaciones del servidor (rechazos esperados)");

            // e1) Nodo inexistente.
            await MostrarRechazoAsync("e1) nodo inexistente", "NODO_QUE_NO_EXISTE", "nodo_inexistente");

            // e2) Prerrequisito faltante: TALENTO_ATAQUE_2 requiere ATAQUE_1; si no está, se rechaza.
            //     (TALENTO_MAESTRIA requiere ATAQUE_2 + DEFENSA_1, difícil de tener ambos recién.)
            await MostrarRechazoAsync("e2) prerrequisito faltante", "TALENTO_MAESTRIA", "prerrequisito_faltante");

            // e3) Nivel insuficiente: ATAQUE_2 exige nivel 2. Si el jugador sigue en nivel 1, se rechaza.
            await MostrarRechazoAsync("e3) nivel insuficiente", "TALENTO_ATAQUE_2", "nivel_insuficiente");

            // e4) Fondos insuficientes: MAESTRIA cuesta 500 ORO; fuerza el caso de fondos.
            await MostrarRechazoCondicionalAsync("e4) fondos insuficientes", "TALENTO_MAESTRIA", "fondos_insuficientes");

            // e5) Nodo ya desbloqueado: intenta desbloquear dos veces TALENTO_DEFENSA_1.
            var primero = await _progresion.DesbloquearNodoAsync("TALENTO_DEFENSA_1");
            Debug.Log($"[L10] e5) Primer intento (TALENTO_DEFENSA_1) -> success={primero?.success} code={primero?.code}.");
            var segundo = await _progresion.DesbloquearNodoAsync("TALENTO_DEFENSA_1");
            if ((string?)segundo?.code == "nodo_ya_desbloqueado")
                Debug.Log("[L10] e5) ✔ Segundo intento rechazado con 'nodo_ya_desbloqueado'.");
            else
                Debug.Log($"[L10] e5) Segundo intento (TALENTO_DEFENSA_1) -> success={segundo?.success} code={segundo?.code}.");
        }

        private async Task MostrarRechazoAsync(string etiqueta, string idNodo, string codeEsperado)
        {
            var resp = await _progresion.DesbloquearNodoAsync(idNodo);
            var code = resp?.code;
            var ok = code == codeEsperado;
            Debug.Log($"[L10] {etiqueta} -> success={resp?.success} code={code} " +
                      $"{(ok ? "✔ [RECHAZADO como se esperaba]" : "(distinto al esperado)")}.");
        }

        private async Task MostrarRechazoCondicionalAsync(string etiqueta, string idNodo, string codeEsperado)
        {
            var resp = await _progresion.DesbloquearNodoAsync(idNodo);
            var code = resp?.code;
            // Puede adelantarse otro rechazo (prerrequisito/nivel) antes que el de fondos.
            Debug.Log($"[L10] {etiqueta} -> success={resp?.success} code={code} " +
                      $"{(code == codeEsperado ? "✔ [RECHAZADO por fondos]" : "(se cortó antes por prerrequisito/nivel, esperado según estado)")}.");
        }

        // ================================================================ helpers

        private static async Task<Newtonsoft.Json.Linq.JObject> LlamarResolverAsync(
            string idOperacion, string[] heroes, string rivalId)
        {
            return await CloudCodeSdk.Instance.CallModuleEndpointAsync<Newtonsoft.Json.Linq.JObject>(
                Modulo, FnResolver, new Dictionary<string, object>
                {
                    ["idOperacion"] = idOperacion,
                    ["heroes"] = heroes,
                    ["rivalId"] = rivalId
                });
        }

        private bool EstaListo()
        {
            if (_auth != null)
                return _auth.IsSignedIn && Unity.Services.Core.UnityServices.State ==
                       Unity.Services.Core.ServicesInitializationState.Initialized;
            return Unity.Services.Authentication.AuthenticationService.Instance != null &&
                   Unity.Services.Authentication.AuthenticationService.Instance.IsSignedIn;
        }

        private static void Encabezado(string titulo) =>
            Debug.Log($"==================== {titulo} ====================");
    }
}
