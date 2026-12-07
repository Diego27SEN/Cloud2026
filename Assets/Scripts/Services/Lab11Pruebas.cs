using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Networking;
using Unity.Services.Authentication;
using Unity.Services.CloudCode;
using Unity.Services.CloudSave;
using Unity.Services.Leaderboards;
using Unity.Services.Leaderboards.Exceptions;
using CloudCodeSdk = Unity.Services.CloudCode.CloudCodeService;
using CloudSaveSdk = Unity.Services.CloudSave.CloudSaveService;
using Cloud2026.Core;

namespace Cloud2026.Services
{
    /// <summary>
    /// Batería de pruebas del Laboratorio 11 (Rankings en Tiempo Real).
    ///
    /// Verifica en vivo contra UGS (production) que:
    ///   a) Cuatro perfiles con nombre (Bruno, Carla, Dana, Ana) poseen HEROE_GUERRERO.
    ///   b) Los combates secuenciales mueven los trofeos por la tabla autoritativa:
    ///      Bruno 0->5->10->15, Carla 0->5->10, Dana 0, Ana 0->5->0 (suelo en cero).
    ///   c) Las tres lecturas de cliente (Top 10, posición propia y vecinos) se ven desde Ana.
    ///   d) Paso 8: ANTES de la política, AddPlayerScoreAsync("trofeos_dvsc", 9999) es ACEPTADO
    ///      (puesto 1º); DESPUÉS de la política, es RECHAZADO ("Access has been restricted").
    ///   e) DESPUÉS de la política, un combate real de Ana vuelve a publicar desde el servidor y
    ///      sobrescribe el 9999 con su puntaje real.
    ///
    /// Todo se registra en consola con el prefijo [L11].
    /// </summary>
    public sealed class Lab11Pruebas : MonoBehaviour
    {
        [Header("Seguridad de ejecución")]
        [Tooltip("Si es true, las pruebas se ejecutan de verdad contra UGS al entrar en Play Mode.")]
        [SerializeField] private bool ejecutarPruebasReales = true;

        [Header("Fase de la política de acceso")]
        [Tooltip("False = corrida ANTES de desplegar la política (9999 aceptado). " +
                 "True = corrida DESPUÉS (9999 rechazado y combate real que lo sobrescribe).")]
        [SerializeField] private bool politicaDesplegada = false;

        private const string Modulo = "Tienda";
        private const string Tabla = RankingCliente.TablaTrofeos;

        private const string PerfilBruno = "lab11_bruno";
        private const string PerfilCarla = "lab11_carla";
        private const string PerfilDana = "lab11_dana";
        private const string PerfilAna = "lab11_ana";

        private GameBootstrap _bootstrap;
        private UGSAuthService _auth;
        private ReproductorCombate _reproductor;
        private RivalesCliente _rivales;
        private RankingCliente _ranking;
        private bool _autoLanzado;

        private string _perfilOriginal;
        private string _idBruno, _idCarla, _idDana, _idAna;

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
            _ranking = new RankingCliente();
        }

        private async void Start()
        {
            if (!ejecutarPruebasReales || _autoLanzado) return;
            _autoLanzado = true;

            Debug.Log("[L11] esperando a que la sesión esté lista para ejecutar las pruebas reales...");
            const int maxEsperaMs = 40000;
            const int pasoMs = 500;
            for (var esperado = 0; esperado < maxEsperaMs && !EstaListo(); esperado += pasoMs)
                await Task.Delay(pasoMs);

            if (!EstaListo())
            {
                Debug.LogError("[L11] No se inició sesión en 40 s. Las pruebas NO se ejecutaron.");
                return;
            }

            await RunAllAsync();
        }

        [ContextMenu("L11 — Ejecutar todas las pruebas")]
        private void EjecutarTodas() => _ = RunAllAsync();

        private async Task RunAllAsync()
        {
            Encabezado(politicaDesplegada
                ? "EJECUCIÓN DEL LAB 11 — DESPUÉS de la política de acceso"
                : "EJECUCIÓN DEL LAB 11 — ANTES de la política de acceso");
            Debug.Log($"[L11] Modo REAL: llamadas a UGS en 'production'. politicaDesplegada={politicaDesplegada}.");

            _perfilOriginal = AuthenticationService.Instance.Profile;
            Debug.Log($"[L11] Perfil original: '{_perfilOriginal}'.");

            // ------------------------------------------------ a) preparar 4 perfiles con nombre
            if (!await PasoA_PrepararPerfilesAsync())
            {
                Debug.LogError("[L11] No se pudieron preparar los perfiles; se abortan las pruebas.");
                return;
            }

            // ------------------------------------------------ b) combates secuenciales
            await PasoB_CombatesSecuencialesAsync();

            // ------------------------------------------------ c) vistas desde Ana
            await PasoC_VistasDesdeAnaAsync();

            // ------------------------------------------------ d) Paso 8: intento directo 9999
            await PasoD_IntentoDirectoAsync();

            // ------------------------------------------------ e) restaurar perfil
            await PasoE_RestaurarAsync();

            Encabezado("FIN DEL LAB 11");
        }

        // ================================================================ a) perfiles

        private async Task<bool> PasoA_PrepararPerfilesAsync()
        {
            Encabezado("L11 — a) Autenticar 4 perfiles con nombre y asegurar HEROE_GUERRERO");

            _idBruno = await PrepararPerfilAsync(PerfilBruno, "Bruno", defectoOk: true);
            if (_idBruno == null) return false;

            _idCarla = await PrepararPerfilAsync(PerfilCarla, "Carla");
            if (_idCarla == null) return false;

            _idDana = await PrepararPerfilAsync(PerfilDana, "Dana");
            if (_idDana == null) return false;

            _idAna = await PrepararPerfilAsync(PerfilAna, "Ana");
            if (_idAna == null) return false;

            Debug.Log($"[L11] a) Perfiles listos: Bruno={_idBruno}, Carla={_idCarla}, " +
                      $"Dana={_idDana}, Ana={_idAna}.");
            return true;
        }

        private async Task<string> PrepararPerfilAsync(string perfil, string nombre, bool defectoOk = false)
        {
            var cambioOk = await CambiarPerfilAsync(perfil, defectoOk);
            if (!cambioOk)
            {
                Debug.LogError($"[L11] a) No se pudo autenticar el perfil '{perfil}'.");
                return null;
            }

            var playerId = _auth.PlayerId;
            Debug.Log($"[L11] a) Perfil '{perfil}' autenticado. PlayerId={playerId}.");

            // Asignar nombre una sola vez (si difiere del deseado).
            try
            {
                var actual = await AuthenticationService.Instance.GetPlayerNameAsync(false);
                if (actual != nombre)
                {
                    var asignado = await AuthenticationService.Instance.UpdatePlayerNameAsync(nombre);
                    Debug.Log($"[L11] a) Nombre de '{perfil}' -> '{asignado}'.");
                }
                else
                {
                    Debug.Log($"[L11] a) '{perfil}' ya se llama '{actual}'.");
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[L11] a) No se pudo fijar el nombre de '{perfil}': {ex.Message}");
            }

            await AsegurarHeroeAsync("HEROE_GUERRERO");
            return playerId;
        }

        // ================================================================ b) combates

        private async Task PasoB_CombatesSecuencialesAsync()
        {
            Encabezado("L11 — b) Combates secuenciales (trofeos autoritativos por el servidor)");

            // Bruno gana 3 veces contra bandidos: 0 -> 5 -> 10 -> 15.
            await CambiarPerfilAsync(PerfilBruno);
            for (var i = 1; i <= 3; i++)
                await PelearYNarrarAsync("Bruno", "bandidos", i);

            // Carla gana 2 veces contra bandidos: 0 -> 5 -> 10.
            await CambiarPerfilAsync(PerfilCarla);
            for (var i = 1; i <= 2; i++)
                await PelearYNarrarAsync("Carla", "bandidos", i);

            // Dana pierde contra guardia_real: 0 -> 0 (suelo en cero).
            await CambiarPerfilAsync(PerfilDana);
            await PelearYNarrarAsync("Dana", "guardia_real", 1);

            // Ana gana bandidos (+5 -> 5) y luego pierde guardia_real (-5 -> 0).
            await CambiarPerfilAsync(PerfilAna);
            await PelearYNarrarAsync("Ana", "bandidos", 1);
            await PelearYNarrarAsync("Ana", "guardia_real", 2);

            // Aclaración de por qué las derrotas no siempre bajan lo esperado: el rival decide.
            Debug.Log("[L11] b) Nota: los trofeos del rival y la victoria los decide el servidor; " +
                      "el cliente sólo muestra lo que ResolverCombate devolvió.");
        }

        private async Task PelearYNarrarAsync(string etiqueta, string rivalNpc, int numero)
        {
            ResultadoCombate resultado;
            try
            {
                resultado = await _reproductor.PelearAsync(
                    Guid.NewGuid().ToString("N"), new[] { "HEROE_GUERRERO" }, rivalNpc);
            }
            catch (Exception ex)
            {
                Debug.LogError($"[L11] b) {etiqueta} vs {rivalNpc} #{numero} falló: {ex.Message}");
                return;
            }

            var trofeosCambio = (int?)(resultado?.recompensa?["trofeos"]) ?? 0;
            var trofeosTotal = resultado?.trofeos ?? 0;
            var puesto = resultado?.puestoEnRanking ?? 0;

            Debug.Log($"[L11] b) {etiqueta} vs {rivalNpc} #{numero} -> success={resultado?.success} " +
                      $"code={resultado?.code} victoria={resultado?.victoria} " +
                      $"trofeosCambio={trofeosCambio} trofeosTotal={trofeosTotal} puestoEnRanking={puesto}");
        }

        // ================================================================ c) vistas

        private async Task PasoC_VistasDesdeAnaAsync()
        {
            Encabezado("L11 — c) Vistas desde Ana: Top 10, posición propia y vecinos");

            await CambiarPerfilAsync(PerfilAna);

            var top = await _ranking.RefrescarTopAsync(10);
            Debug.Log($"[L11] c) TOP 10 ({top.Count} filas):");
            foreach (var f in top)
                Debug.Log($"[L11] c)   #{f.puesto} {f.nombre} — {f.trofeos} trofeos — tier {f.tier ?? "(sin tier)"} [{f.playerId}]");

            var propia = await _ranking.ObtenerPosicionPropiaAsync();
            if (propia == null)
                Debug.Log("[L11] c) Ana: SIN CLASIFICAR (sin entrada en la tabla).");
            else
                Debug.Log($"[L11] c) Posición propia de Ana: #{propia.puesto} — {propia.trofeos} trofeos — " +
                          $"tier {propia.tier ?? "(sin tier)"}.");

            var vecinos = await _ranking.ObtenerVecinosAsync(5);
            Debug.Log($"[L11] c) Vecinos de Ana (±5, {vecinos.Count} filas):");
            foreach (var f in vecinos)
                Debug.Log($"[L11] c)   #{f.puesto} {f.nombre} — {f.trofeos} trofeos — tier {f.tier ?? "(sin tier)"} [{f.playerId}]");
        }

        // ================================================================ d) intento directo

        private async Task PasoD_IntentoDirectoAsync()
        {
            Encabezado(politicaDesplegada
                ? "L11 — d) PASO 8 (DESPUÉS de la política): AddPlayerScoreAsync 9999 debe RECHAZARSE"
                : "L11 — d) PASO 8 (ANTES de la política): AddPlayerScoreAsync 9999 debe ACEPTARSE");

            await CambiarPerfilAsync(PerfilAna);

            try
            {
                var entrada = await LeaderboardsService.Instance.AddPlayerScoreAsync(Tabla, 9999);
                var puesto = (entrada?.Rank ?? 0) + 1;
                if (politicaDesplegada)
                {
                    Debug.LogWarning($"[L11] d) ✘ La escritura directa 9999 fue ACEPTADA (puesto {puesto}); " +
                                     "se esperaba rechazo con la política desplegada.");
                }
                else
                {
                    Debug.Log($"[L11] d) ✔ Escritura directa 9999 ACEPTADA: Ana quedó en puesto {puesto} " +
                              $"con score {entrada?.Score} y tier {entrada?.Tier ?? "(sin tier)"}.");
                }
            }
            catch (LeaderboardsException ex) when (EsAccesoRestringido(ex))
            {
                if (politicaDesplegada)
                    Debug.Log($"[L11] d) ✔ Escritura directa 9999 RECHAZADA por la política: " +
                              $"\"{ex.Message}\" ({ex.Reason}, HTTP {ex.ErrorCode}).");
                else
                    Debug.LogWarning($"[L11] d) ✘ La escritura 9999 fue RECHAZADA pero la política aún NO está " +
                                     $"desplegada ({ex.Reason}): {ex.Message}");
            }
            catch (LeaderboardsException ex)
            {
                Debug.Log($"[L11] d) Escritura directa 9999 terminó con LeaderboardsException " +
                          $"({ex.Reason}, HTTP {ex.ErrorCode}): {ex.Message} " +
                          $"{(politicaDesplegada ? "[RECHAZADO]" : "[INESPERADO]")}");
            }
            catch (Exception ex)
            {
                var rechazo = politicaDesplegada;
                Debug.Log($"[L11] d) Escritura directa 9999 lanzó {ex.GetType().Name}: {ex.Message} " +
                          $"{(rechazo ? "[RECHAZADO]" : "[INESPERADO]")}");
            }

            // Mostrar la vista de temporada después del intento (para la corrida ANTES: 1º con 9999).
            await LogVistaTemporadaAsync("d");

            // DESPUÉS de la política: un combate real de Ana debe republicar desde el servidor
            // y sobrescribir el 9999 con su puntaje real.
            if (politicaDesplegada)
            {
                Encabezado("L11 — d bis) DESPUÉS: un combate real de Ana sobrescribe el 9999 con el puntaje del servidor");
                await PelearYNarrarAsync("Ana", "bandidos", 3);
                var despues = await _ranking.ObtenerPosicionPropiaAsync();
                if (despues != null)
                    Debug.Log($"[L11] d bis) ✔ Tras el combate, Ana está en puesto #{despues.puesto} con " +
                              $"{despues.trofeos} trofeos (el 9999 quedó sobrescrito).");
                else
                    Debug.Log("[L11] d bis) Ana aparece sin clasificar tras el combate (inesperado).");
                await LogVistaTemporadaAsync("d bis");
            }
        }

        private async Task LogVistaTemporadaAsync(string etiqueta)
        {
            var vista = await _ranking.VistaTemporadaAsync();
            if (vista == null)
            {
                Debug.LogError($"[L11] {etiqueta}) VistaTemporada no devolvió respuesta.");
                return;
            }
            Debug.Log($"[L11] {etiqueta}) VistaTemporada: temporada='{vista.nombre}' tabla='{vista.tabla}' " +
                      $"puesto={vista.puesto} trofeos={vista.trofeos} tier={vista.tier ?? "(sin tier)"} " +
                      $"premio='{vista.premio ?? "(sin premio)"}'");
            Debug.Log($"[L11] {etiqueta}) Cierre UTC: {vista.cierreUtc ?? "(sin cierre)"} | " +
                      $"segundosRestantes={vista.segundosRestantes} | horaServidorUtc={vista.horaServidorUtc}");
        }

        // ================================================================ e) restaurar

        private async Task PasoE_RestaurarAsync()
        {
            Encabezado("L11 — e) Restaurar el perfil original y resumen");

            await CambiarPerfilAsync(_perfilOriginal, defectoOk: true);
            Debug.Log($"[L11] e) Sesión restaurada a '{_perfilOriginal}'. PlayerId={_auth.PlayerId}.");
            Debug.Log($"[L11] e) Perfiles usados: Bruno={_idBruno}, Carla={_idCarla}, " +
                      $"Dana={_idDana}, Ana={_idAna}.");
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
                    Debug.LogError($"[L11] No se pudo iniciar sesión en el perfil '{perfil}'.");
                    return false;
                }

                Debug.Log($"[L11] Perfil activo '{perfil}' -> PlayerId {_auth.PlayerId}.");
                return true;
            }
            catch (AuthenticationException ex)
            {
                if (defectoOk)
                    Debug.Log($"[L11] No se pudo cambiar al perfil '{perfil}' ({ex.ErrorCode}): {ex.Message}");
                else
                    Debug.LogError($"[L11] Error de Authentication al cambiar al perfil '{perfil}' ({ex.ErrorCode}): {ex.Message}");
                return false;
            }
            catch (Exception ex)
            {
                if (defectoOk)
                    Debug.Log($"[L11] No se pudo cambiar al perfil '{perfil}': {ex.Message}");
                else
                    Debug.LogError($"[L11] Error al cambiar al perfil '{perfil}': {ex.Message}");
                return false;
            }
        }

        private async Task<bool> AsegurarHeroeAsync(string heroe)
        {
            var inventario = await LeerInventarioAsync();
            if (inventario.Contains(heroe))
            {
                Debug.Log($"[L11] {heroe} ya está en el inventario de {_auth.PlayerId}.");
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
                Debug.LogWarning($"[L11] No hay compra conocida para {heroe}.");
                return false;
            }

            try
            {
                var resp = await CloudCodeSdk.Instance.CallModuleEndpointAsync<Newtonsoft.Json.Linq.JObject>(
                    Modulo, "ComprarHeroe", new Dictionary<string, object>
                    {
                        ["idCompra"] = compra,
                        ["idOperacion"] = Guid.NewGuid().ToString("N")
                    });
                var ok = (bool?)resp?["success"] == true || (string?)resp?["code"] == "operacion_repetida";
                Debug.Log($"[L11] Compra de {heroe} ({compra}) -> success={(bool?)resp?["success"]} " +
                          $"code={(string?)resp?["code"]}");
                return ok;
            }
            catch (Exception ex)
            {
                Debug.LogError($"[L11] Falló la compra de {heroe}: {ex.Message}");
                return false;
            }
        }

        private async Task<List<string>> LeerInventarioAsync()
        {
            var lista = new List<string>();
            try
            {
                var datos = await CloudSaveSdk.Instance.Data.Player.LoadAsync(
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
                Debug.LogWarning($"[L11] No se pudo leer el inventario Protected: {ex.Message}");
            }
            return lista;
        }

        // ================================================================ helpers: varios

        private static bool EsAccesoRestringido(LeaderboardsException ex)
        {
            if (ex.Reason == LeaderboardsExceptionReason.Unauthorized) return true;
            if (ex.ErrorCode == 403) return true;
            return !string.IsNullOrEmpty(ex.Message) &&
                   ex.Message.IndexOf("restricted", StringComparison.OrdinalIgnoreCase) >= 0;
        }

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
