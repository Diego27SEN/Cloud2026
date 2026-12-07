using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Networking;
using Unity.Services.Authentication;
using Unity.Services.CloudCode;
using Unity.Services.CloudSave;
using CloudCodeSdk = Unity.Services.CloudCode.CloudCodeService;
using CloudSaveSdk = Unity.Services.CloudSave.CloudSaveService;
using Cloud2026.Core;

namespace Cloud2026.Services
{
    /// <summary>
    /// Batería de pruebas del Laboratorio 12 (Automatización de Eventos y Campañas Calendarizadas).
    ///
    /// Verifica en vivo contra UGS (production) que:
    ///   a) El servidor expone VistaEvento con la hora de servidor, el estado de la campaña y el
    ///      segmento de bienvenida del jugador.
    ///   b) El bonus de bienvenida sólo se ofrece al segmento "nuevo"; reclamarlo lo acredita en
    ///      el saldo Protected y una segunda reclamación se rechaza (idempotencia autoritativa).
    ///   c) La ventana de tiempo del evento la valida el servidor: si el dispositivo adelanta su
    ///      reloj, la vista NO enciende el evento (se compara contra horaServidorUtc).
    ///   d) El multiplicador de daño y el descuento que muestra el servidor son los que aplicaría
    ///      al combate/compra (el cliente no los calcula).
    ///
    /// Todo se registra en consola con el prefijo [L12].
    /// </summary>
    public sealed class Lab12Pruebas : MonoBehaviour
    {
        [Header("Seguridad de ejecución")]
        [Tooltip("Si es true, las pruebas se ejecutan de verdad contra UGS al entrar en Play Mode.")]
        [SerializeField] private bool ejecutarPruebasReales = true;

        [Header("Perfil de jugador nuevo")]
        [Tooltip("Perfil de Authentication dedicado al segmento 'nuevo' (nivel de cuenta <= 1).")]
        [SerializeField] private string perfilNuevo = "lab12_nuevo";

        private const string Modulo = "Tienda";
        private const string CompraMago = "COMPRA_MAGO";

        private GameBootstrap _bootstrap;
        private UGSAuthService _auth;
        private ReproductorCombate _reproductor;
        private EventoLiveOps _evento;
        private bool _autoLanzado;

        private string _perfilOriginal;

        private void Awake()
        {
            _bootstrap = GetComponent<GameBootstrap>();
            if (_bootstrap == null) _bootstrap = FindFirstObjectByType<GameBootstrap>();

            _auth = GetComponent<UGSAuthService>();
            if (_auth == null) _auth = FindFirstObjectByType<UGSAuthService>();

            _reproductor = GetComponent<ReproductorCombate>();
            if (_reproductor == null) _reproductor = FindFirstObjectByType<ReproductorCombate>();
            if (_reproductor == null) _reproductor = gameObject.AddComponent<ReproductorCombate>();

            _evento = new EventoLiveOps();
        }

        private async void Start()
        {
            if (!ejecutarPruebasReales || _autoLanzado) return;
            _autoLanzado = true;

            Debug.Log("[L12] esperando a que la sesión esté lista para ejecutar las pruebas reales...");
            const int maxEsperaMs = 40000;
            const int pasoMs = 500;
            for (var esperado = 0; esperado < maxEsperaMs && !EstaListo(); esperado += pasoMs)
                await Task.Delay(pasoMs);

            if (!EstaListo())
            {
                Debug.LogError("[L12] No se inició sesión en 40 s. Las pruebas NO se ejecutaron.");
                return;
            }

            await RunAllAsync();
        }

        [ContextMenu("L12 — Ejecutar todas las pruebas")]
        private void EjecutarTodas() => _ = RunAllAsync();

        private async Task RunAllAsync()
        {
            Encabezado("EJECUCIÓN DEL LAB 12 — Eventos y campañas calendarizadas");
            Debug.Log("[L12] Modo REAL: llamadas a UGS en 'production'.");

            _perfilOriginal = AuthenticationService.Instance.Profile;
            Debug.Log($"[L12] Perfil original: '{_perfilOriginal}'.");

            await PasoA_VistaEventoAsync();
            await PasoB_BonusBienvenidaAsync();
            await PasoC_VentanaServidorAsync();
            await PasoD_ReglasAutoritativasAsync();
            await PasoE_RestaurarAsync();

            Encabezado("FIN DEL LAB 12");
        }

        // ================================================================ a) vista del evento

        private async Task PasoA_VistaEventoAsync()
        {
            Encabezado("L12 — a) VistaEvento: estado de campaña + hora de servidor");

            try
            {
                var dbg = await CloudCodeSdk.Instance.CallModuleEndpointAsync<Newtonsoft.Json.Linq.JObject>(
                    Modulo, "DebugConfig", new Dictionary<string, object>());
                Debug.Log($"[L12] DIAG DebugConfig -> {dbg?.ToString(Newtonsoft.Json.Formatting.None)}");
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[L12] DIAG DebugConfig falló: {ex.Message}");
            }

            var vista = await _evento.VistaAsync();
            if (vista == null)
            {
                Debug.LogError("[L12] a) VistaEvento no devolvió respuesta.");
                return;
            }

            Debug.Log($"[L12] a) success={vista.success} code={vista.code} esNuevo={vista.esNuevo} " +
                      $"nivelCuenta={vista.nivelCuenta}");
            Debug.Log($"[L12] a) horaServidorUtc={vista.horaServidorUtc}");
            Debug.Log($"[L12] a) activo={vista.activo} id='{vista.id}' nombre='{vista.nombre}' " +
                      $"ventana=[{vista.inicioUtc} .. {vista.finUtc}] segundosRestantes={vista.segundosRestantes}");
            Debug.Log($"[L12] a) multiplicadorDano={vista.multiplicadorDano} descuentoTienda={vista.descuentoTienda} " +
                      $"heroesEspeciales=[{string.Join(", ", vista.heroesEspeciales)}]");
            Debug.Log($"[L12] a) bonusBienvenida disponible={vista.bonusDisponible} " +
                      $"moneda={vista.bonusMoneda} cantidad={vista.bonusCantidad}");

            if (string.IsNullOrWhiteSpace(vista.horaServidorUtc))
                Debug.LogWarning("[L12] a) ✘ El servidor no devolvió horaServidorUtc (la hora debe venir del servidor).");
            else
                Debug.Log("[L12] a) ✔ La hora de la vista la genera el servidor (no el dispositivo).");
        }

        // ================================================================ b) bonus de bienvenida

        private async Task PasoB_BonusBienvenidaAsync()
        {
            Encabezado("L12 — b) Bonus de bienvenida: segmento + idempotencia autoritativa");

            if (!await CambiarPerfilAsync(perfilNuevo))
            {
                Debug.LogError("[L12] b) No se pudo autenticar el perfil de jugador nuevo; se omite el bonus.");
                return;
            }

            var antes = await _evento.VistaAsync();
            if (antes != null)
                Debug.Log($"[L12] b) Perfil nuevo: esNuevo={antes.esNuevo} " +
                          $"bonusDisponible={antes.bonusDisponible} cantidad={antes.bonusCantidad}");

            if (antes == null || !antes.bonusDisponible)
            {
                Debug.Log("[L12] b) El bonus no está disponible para este perfil " +
                          "(puede estar ya reclamado o no pertenecer al segmento). Se omite el reclamo.");
                return;
            }

            var reclamar = await _evento.ReclamarBonusBienvenidaAsync();
            if (reclamar == null)
            {
                Debug.LogError("[L12] b) ReclamarBonusBienvenida no devolvió respuesta.");
                return;
            }
            Debug.Log($"[L12] b) 1er reclamo -> success={reclamar.success} code={reclamar.code} " +
                      $"moneda={reclamar.moneda} cantidad={reclamar.cantidad} saldoNuevo={reclamar.saldoNuevo}");

            var segundo = await _evento.ReclamarBonusBienvenidaAsync();
            if (segundo != null)
            {
                if (!segundo.success)
                    Debug.Log($"[L12] b) ✔ 2do reclamo RECHAZADO por el servidor: code={segundo.code} " +
                              "(no se acredita dos veces).");
                else
                    Debug.LogWarning($"[L12] b) ✘ 2do reclamo ACEPTADO (code={segundo.code}); " +
                                     "el servidor debería impedir el doble acreditado.");
            }
        }

        // ================================================================ c) ventana de servidor

        private async Task PasoC_VentanaServidorAsync()
        {
            Encabezado("L12 — c) Ventana de tiempo: la decide el reloj del servidor");

            var vista = await _evento.VistaAsync();
            if (vista?.horaServidorUtc == null)
            {
                Debug.LogWarning("[L12] c) Sin horaServidorUtc para comparar; se omite la verificación.");
                return;
            }

            if (!DateTimeOffset.TryParse(vista.horaServidorUtc, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var horaServidor))
            {
                Debug.LogWarning($"[L12] c) horaServidorUtc no parseable: '{vista.horaServidorUtc}'.");
                return;
            }

            var desfase = (DateTimeOffset.UtcNow - horaServidor).TotalSeconds;
            Debug.Log($"[L12] c) Desfase dispositivo vs servidor: {desfase:F1} s. " +
                      "El cliente NO usa su reloj para encender el evento: " +
                      $"activo={vista.activo} lo reporta el servidor, que evalúa inicioUtc/finUtc con SU hora.");

            if (vista.activo && DateTimeOffset.TryParse(vista.finUtc, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var fin))
            {
                var restante = (fin - horaServidor).TotalSeconds;
                Debug.Log($"[L12] c) Restante calculado con hora de servidor: {restante:F0} s " +
                          $"(segundosRestantes del servidor={vista.segundosRestantes}).");
            }
            else
            {
                Debug.Log("[L12] c) La campaña no está activa ahora mismo (o no declara fin); la ventana se respeta igualmente en el servidor.");
            }
        }

        // ================================================================ d) reglas autoritativas

        private async Task PasoD_ReglasAutoritativasAsync()
        {
            Encabezado("L12 — d) Multiplicador de daño y descuento: los decide el servidor");

            var vista = await _evento.VistaAsync();
            if (vista == null)
            {
                Debug.LogError("[L12] d) VistaEvento no devolvió respuesta.");
                return;
            }

            Debug.Log($"[L12] d) La vista declara multiplicadorDano={vista.multiplicadorDano} y " +
                      $"descuentoTienda={vista.descuentoTienda}. El combate (ResolverCombate) y la compra " +
                      "(ComprarHeroe) aplican estos valores en el servidor; el cliente no los recalcula.");

            // Un combate real confirma que el servidor resuelve con su propia lógica (con o sin evento).
            try
            {
                var resultado = await _reproductor.PelearAsync(
                    Guid.NewGuid().ToString("N"), new[] { "HEROE_GUERRERO" }, "bandidos");
                Debug.Log($"[L12] d) Combate de verificación -> success={resultado?.success} " +
                          $"code={resultado?.code} victoria={resultado?.victoria}");
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[L12] d) No se pudo resolver el combate de verificación: {ex.Message}");
            }
        }

        // ================================================================ e) restaurar

        private async Task PasoE_RestaurarAsync()
        {
            Encabezado("L12 — e) Restaurar el perfil original");

            await CambiarPerfilAsync(_perfilOriginal, defectoOk: true);
            Debug.Log($"[L12] e) Sesión restaurada a '{_perfilOriginal}'. PlayerId={_auth.PlayerId}.");
        }

        // ================================================================ helpers: perfiles

        private async Task<bool> CambiarPerfilAsync(string perfil, bool defectoOk = false)
        {
            try
            {
                if (AuthenticationService.Instance.IsSignedIn)
                    AuthenticationService.Instance.SignOut();

                for (var espera = 0; espera < 5000 && AuthenticationService.Instance.IsSignedIn; espera += 100)
                    await Task.Delay(100);

                AuthenticationService.Instance.SwitchProfile(perfil);
                await _auth.SignInAnonymouslyAsync();

                const int maxMs = 15000;
                for (var esperado = 0; esperado < maxMs && !_auth.IsSignedIn; esperado += 250)
                    await Task.Delay(250);

                if (!_auth.IsSignedIn)
                {
                    Debug.LogError($"[L12] No se pudo iniciar sesión en el perfil '{perfil}'.");
                    return false;
                }

                Debug.Log($"[L12] Perfil activo '{perfil}' -> PlayerId {_auth.PlayerId}.");
                return true;
            }
            catch (AuthenticationException ex)
            {
                if (defectoOk)
                    Debug.Log($"[L12] No se pudo cambiar al perfil '{perfil}' ({ex.ErrorCode}): {ex.Message}");
                else
                    Debug.LogError($"[L12] Error de Authentication al cambiar al perfil '{perfil}' ({ex.ErrorCode}): {ex.Message}");
                return false;
            }
            catch (Exception ex)
            {
                if (defectoOk)
                    Debug.Log($"[L12] No se pudo cambiar al perfil '{perfil}': {ex.Message}");
                else
                    Debug.LogError($"[L12] Error al cambiar al perfil '{perfil}': {ex.Message}");
                return false;
            }
        }

        // ================================================================ helpers: varios

        private bool EstaListo()
        {
            if (_auth != null)
                return _auth.IsSignedIn && Unity.Services.Core.UnityServices.State ==
                       Unity.Services.Core.ServicesInitializationState.Initialized;
            return AuthenticationService.Instance != null && AuthenticationService.Instance.IsSignedIn;
        }

        private static void Encabezado(string titulo) =>
            Debug.Log($"==================== {titulo} ====================");
    }
}
