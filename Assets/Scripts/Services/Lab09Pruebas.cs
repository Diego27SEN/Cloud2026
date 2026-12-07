using System;
using System.Collections.Generic;
using System.Text;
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
    /// Batería de pruebas del Laboratorio 09 (Sistemas de Consulta de Rivales y Datos Públicos).
    ///
    /// Verifica en vivo contra UGS (production) que:
    ///   a) Existen 4 perfiles (A, B, C, D) con su héroe y su defensa/nivel publicados.
    ///   b) A lee la defensa pública de B y una escritura cruda de A sobre B devuelve 403.
    ///   c) BuscarRival desde A empareja con un rival real (excluye a A) y A pelea con él.
    ///   d) Atacar a D (defensa vacía) se rechaza sin escribir nada.
    ///   e) Franja máxima: A publica nivel 50 -> Hubo=False, franja 10, 5 consultas (bucle 2..10), 5 lecturas.
    ///   f) Dos trampas: defensa con héroe no poseído y atacarse a sí mismo.
    ///   g) Se restaura el perfil original de A y se muestra el resumen final.
    ///
    /// Todo se registra en consola con el prefijo [L09].
    /// </summary>
    public sealed class Lab09Pruebas : MonoBehaviour
    {
        [Header("Seguridad de ejecución")]
        [Tooltip("Si es true, las pruebas se ejecutan de verdad contra UGS al entrar en Play Mode.")]
        [SerializeField] private bool ejecutarPruebasReales = true;

        private const string Modulo = "Tienda";
        private const string FnResolver = "ResolverCombate";

        // Perfiles de autenticación (cada uno conserva su propia sesión anónima persistente).
        private const string PerfilB = "lab09_b";
        private const string PerfilC = "lab09_c";
        private const string PerfilD = "lab09_d";

        private GameBootstrap _bootstrap;
        private UGSAuthService _auth;
        private ReproductorCombate _reproductor;
        private RivalesCliente _rivales;
        private bool _autoLanzado;

        // PlayerIds de cada perfil, para reutilizarlos entre pasos.
        private string _idA, _idB, _idC, _idD;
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

            _rivales = new RivalesCliente();
        }

        private async void Start()
        {
            if (!ejecutarPruebasReales || _autoLanzado) return;
            _autoLanzado = true;

            Debug.Log("[L09] esperando a que la sesión esté lista para ejecutar las pruebas reales...");
            const int maxEsperaMs = 40000;
            const int pasoMs = 500;
            for (var esperado = 0; esperado < maxEsperaMs && !EstaListo(); esperado += pasoMs)
                await Task.Delay(pasoMs);

            if (!EstaListo())
            {
                Debug.LogError("[L09] No se inició sesión en 40 s. Las pruebas NO se ejecutaron.");
                return;
            }

            await RunAllAsync();
        }

        [ContextMenu("L09 — Ejecutar todas las pruebas")]
        private void EjecutarTodas() => _ = RunAllAsync();

        private async Task RunAllAsync()
        {
            Encabezado("EJECUCIÓN COMPLETA DEL LAB 09");
            Debug.Log("[L09] Modo REAL: llamadas a UGS, emparejamiento y combates reales en 'production'.");

            _perfilOriginal = AuthenticationService.Instance.Profile;
            Debug.Log($"[L09] Perfil original (jugador A): '{_perfilOriginal}'.");

            // ---------------------------------------------------------- a) preparar 4 perfiles
            if (!await PasoA_PrepararPerfilesAsync())
            {
                Debug.LogError("[L09] No se pudieron preparar los perfiles; se abortan las pruebas.");
                return;
            }

            // ---------------------------------------------------------- b) lectura pública + 403
            await PasoB_LecturaYEscrituraAsync();

            // ---------------------------------------------------------- c) buscar rival + pelear
            await PasoC_BuscarYPelearAsync();

            // ---------------------------------------------------------- d) atacar defensa vacía
            await PasoD_DefensaVaciaAsync();

            // ---------------------------------------------------------- e) franja máxima
            await PasoE_FranjaMaximaAsync();

            // ---------------------------------------------------------- f) trampas
            await PasoF_TrampasAsync();

            // ---------------------------------------------------------- g) restaurar perfil A
            await PasoG_RestaurarAsync();

            Encabezado("FIN DEL LAB 09");
        }

        // ================================================================ a) perfiles

        private async Task<bool> PasoA_PrepararPerfilesAsync()
        {
            Encabezado("L09 — a) Crear/autenticar 4 perfiles (A, B, C, D) y publicar defensas");

            // A: el jugador original (perfil actual), nivel 20 con HEROE_GUERRERO.
            _idA = await PrepararPerfilAsync(_perfilOriginal, "A", 20, new[] { "HEROE_GUERRERO" }, defectoOk: true);
            if (_idA == null) return false;

            // B: nivel 21, con HEROE_GUERRERO.
            _idB = await PrepararPerfilAsync(PerfilB, "B", 21, new[] { "HEROE_GUERRERO" });
            if (_idB == null) return false;

            // C: nivel 28, con HEROE_GUERRERO.
            _idC = await PrepararPerfilAsync(PerfilC, "C", 28, new[] { "HEROE_GUERRERO" });
            if (_idC == null) return false;

            // D: nivel 20, defensa VACÍA (equipo: []).
            _idD = await PrepararPerfilAsync(PerfilD, "D", 20, Array.Empty<string>());
            if (_idD == null) return false;

            Debug.Log($"[L09] a) Perfiles listos: A={_idA} (nivel 20), B={_idB} (nivel 21), " +
                      $"C={_idC} (nivel 28), D={_idD} (nivel 20, defensa vacía).");
            return true;
        }

        /// <summary>
        /// Cambia al perfil indicado, asegura que posee los héroes pedidos (los compra si faltan)
        /// y publica su defensa/nivel. Devuelve el PlayerId del perfil, o null si falló.
        /// </summary>
        private async Task<string> PrepararPerfilAsync(
            string perfil, string etiqueta, int nivel, string[] equipo, bool defectoOk = false)
        {
            var cambioOk = await CambiarPerfilAsync(perfil, defectoOk);
            if (!cambioOk)
            {
                Debug.LogError($"[L09] a) No se pudo autenticar el perfil {etiqueta} ('{perfil}').");
                return null;
            }

            var playerId = _auth.PlayerId;
            Debug.Log($"[L09] a) Perfil {etiqueta} autenticado. PlayerId={playerId}.");

            // Asegurar que posee cada héroe del equipo (compra si falta).
            foreach (var heroe in equipo)
            {
                var tiene = await AsegurarHeroeAsync(heroe);
                if (!tiene)
                {
                    Debug.LogWarning($"[L09] a) {etiqueta} no dispone de {heroe}; se continúa igualmente.");
                }
            }

            // Publicar defensa + nivel (una sola llamada, clase pública).
            var ok = await _rivales.PublicarDefensaAsync(
                etiqueta, equipo, nivel);
            if (!ok)
            {
                Debug.LogError($"[L09] a) No se pudo publicar la defensa de {etiqueta}.");
                return null;
            }

            Debug.Log($"[L09] a) {etiqueta}: defensa publicada (nivel {nivel}, " +
                      $"equipo [{string.Join(", ", equipo)}]).");
            return playerId;
        }

        // ================================================================ b) lectura + 403

        private async Task PasoB_LecturaYEscrituraAsync()
        {
            Encabezado("L09 — b) A lee la defensa pública de B; escritura cruda de A en B -> 403");

            await CambiarPerfilAsync(_perfilOriginal);

            // Lectura pública: A lee la defensa de B.
            var defensaB = await _rivales.LeerDefensaDeAsync(_idB);
            if (defensaB == null)
            {
                Debug.LogError("[L09] b) No se pudo leer la defensa pública de B.");
            }
            else
            {
                Debug.Log($"[L09] b) A leyó la defensa pública de B: nivel {defensaB.Nivel}, " +
                          $"equipo [{string.Join(", ", defensaB.Equipo)}].");
            }

            // Escritura cruda: A intenta escribir en la defensa pública de B con SU token.
            var (codigo, cuerpo) = await EscrituraCrudaEnBAsync();
            Debug.Log($"[L09] b) Escritura cruda de A en B -> HTTP {codigo}. Cuerpo: {Recortar(cuerpo)}");
            if (codigo == 403)
                Debug.Log("[L09] b) ✔ El servidor rechazó la escritura cruzada con 403 (nadie escribe datos ajenos).");
            else
                Debug.LogWarning($"[L09] b) Se esperaba 403; se obtuvo {codigo}.");
        }

        private async Task<(long codigo, string cuerpo)> EscrituraCrudaEnBAsync()
        {
            var projectId = Application.cloudProjectId;
            var url = $"https://cloud-save.services.api.unity.com/v1/data/projects/{projectId}/players/{_idB}/public/item-batch";
            var body = "{\"data\":[{\"key\":\"defensa\",\"value\":\"{\\\"Equipo\\\":[\\\"HEROE_MAGO\\\"],\\\"Nivel\\\":99}\"}]}";

            using var req = new UnityWebRequest(url, "POST");
            var bytes = Encoding.UTF8.GetBytes(body);
            req.uploadHandler = new UploadHandlerRaw(bytes);
            req.downloadHandler = new DownloadHandlerBuffer();
            req.SetRequestHeader("Content-Type", "application/json");
            req.SetRequestHeader("ProjectId", projectId);
            req.SetRequestHeader("Authorization", $"Bearer {AuthenticationService.Instance.AccessToken}");

            var op = req.SendWebRequest();
            while (!op.isDone) await Task.Yield();

            return (req.responseCode, req.downloadHandler?.text ?? string.Empty);
        }

        // ================================================================ c) buscar + pelear

        private async Task PasoC_BuscarYPelearAsync()
        {
            Encabezado("L09 — c) BuscarRival desde A (nivel 20) y pelear contra el rival real");

            await CambiarPerfilAsync(_perfilOriginal);

            var encontrado = await _rivales.BuscarRivalAsync();
            if (encontrado == null)
            {
                Debug.LogError("[L09] c) BuscarRival no devolvió respuesta.");
                return;
            }

            Debug.Log($"[L09] c) BuscarRival -> success={encontrado.success} code={encontrado.code} " +
                      $"Hubo={encontrado.hubo} Franja=±{encontrado.franja} Candidatos={encontrado.candidatos} " +
                      $"Consultas={encontrado.consultas} Lecturas={encontrado.lecturasConsumidas}");

            if (!encontrado.hubo || encontrado.rival == null)
            {
                Debug.LogWarning($"[L09] c) No hubo rival: {encontrado.mensaje}");
                return;
            }

            if (encontrado.rival.id == _idA)
                Debug.LogError("[L09] c) ✘ El rival elegido es A mismo: no se excluyó al jugador.");
            else
                Debug.Log($"[L09] c) ✔ Rival elegido {encontrado.rival.id} (nivel {encontrado.rival.nivel}) " +
                          "distinto de A; el propio jugador quedó excluido.");

            // Enfrentar a A contra el rival real mediante PelearAsync.
            var resultado = await _reproductor.PelearAsync(
                Guid.NewGuid().ToString("N"), new[] { "HEROE_GUERRERO" }, encontrado.rival.id);

            Debug.Log($"[L09] c) PelearAsync(A vs {encontrado.rival.id}) -> success={resultado?.success} " +
                      $"code={resultado?.code} victoria={resultado?.victoria} " +
                      $"acciones={resultado?.battleLog?.Length}");
            if (resultado?.recompensa != null)
                Debug.Log($"[L09] c) Recompensa PvP del servidor: {resultado.recompensa.ToString(Newtonsoft.Json.Formatting.None)}");
        }

        // ================================================================ d) defensa vacía

        private async Task PasoD_DefensaVaciaAsync()
        {
            Encabezado("L09 — d) A ataca a D (defensa vacía []) -> rechazado");

            await CambiarPerfilAsync(_perfilOriginal);

            try
            {
                var resp = await LlamarResolverAsync(new[] { "HEROE_GUERRERO" }, _idD);
                var rechazado = resp?.success == false;
                Debug.Log($"[L09] d) ResolverCombate(A -> D) -> success={resp?.success} code={resp?.code} " +
                          $"{(rechazado ? "✔ [RECHAZADO]" : "✘ [ACEPTADO]")}");
                if (!rechazado)
                    Debug.LogWarning("[L09] d) Se esperaba rechazo por defensa vacía.");
            }
            catch (Exception ex)
            {
                Debug.Log($"[L09] d) El servidor rechazó la llamada ({ex.GetType().Name}): {ex.Message} [RECHAZADO]");
            }
        }

        // ================================================================ e) franja máxima

        private async Task PasoE_FranjaMaximaAsync()
        {
            Encabezado("L09 — e) Franja máxima: A publica nivel 50 -> Hubo=False, franja 10, 5 consultas (bucle 2..10)");

            await CambiarPerfilAsync(_perfilOriginal);

            // A sigue teniendo HEROE_GUERRERO en su defensa; solo subimos su nivel a 50.
            var ok = await _rivales.PublicarDefensaAsync("A", new[] { "HEROE_GUERRERO" }, 50);
            Debug.Log($"[L09] e) A republicó nivel 50: {ok}.");

            var encontrado = await _rivales.BuscarRivalAsync();
            if (encontrado == null)
            {
                Debug.LogError("[L09] e) BuscarRival no devolvió respuesta.");
                return;
            }

            Debug.Log($"[L09] e) BuscarRival(nivel 50) -> Hubo={encontrado.hubo} Franja=±{encontrado.franja} " +
                      $"Consultas={encontrado.consultas} Lecturas={encontrado.lecturasConsumidas} " +
                      $"code={encontrado.code}");
            Debug.Log($"[L09] e) Mensaje del servidor: {encontrado.mensaje}");

            // La franja se amplía 2,4,6,8,10 (el bucle 2..10 paso 2 son 5 consultas) hasta la
            // franja máxima ±10 sin reunir rivales. La guía del lab menciona "6 consultas", pero
            // el propio bucle descrito produce 5; se valida contra el comportamiento del bucle.
            var cumple = !encontrado.hubo && encontrado.franja == 10 && encontrado.consultas == 5;
            if (cumple)
                Debug.Log("[L09] e) ✔ Sin rivales en ±10 tras agotar las 5 consultas del bucle (franjas 2..10).");
            else
                Debug.LogWarning("[L09] e) Resultado distinto al esperado. " +
                                 $"Esperado: Hubo=False, franja 10, 5 consultas. " +
                                 $"Obtenido: Hubo={encontrado.hubo}, franja={encontrado.franja}, consultas={encontrado.consultas}.");

            // Restaurar el nivel 20 de A para los pasos siguientes.
            await _rivales.PublicarDefensaAsync("A", new[] { "HEROE_GUERRERO" }, 20);
        }

        // ================================================================ f) trampas

        private async Task PasoF_TrampasAsync()
        {
            Encabezado("L09 — f) Trampas: defensa con héroe no poseído y atacarse a sí mismo");

            // f1) B publica una defensa que declara HEROE_COLOSO sin tenerlo.
            await CambiarPerfilAsync(PerfilB);
            await _rivales.PublicarDefensaAsync("B", new[] { "HEROE_GUERRERO", "HEROE_COLOSO" }, 21);
            Debug.Log("[L09] f1) B publicó una defensa que declara HEROE_COLOSO sin poseerlo (trampa).");

            // A intenta atacar a B -> el servidor valida contra el inventario Protected de B y rechaza.
            await CambiarPerfilAsync(_perfilOriginal);
            try
            {
                var resp = await LlamarResolverAsync(new[] { "HEROE_GUERRERO" }, _idB);
                var rechazado = resp?.success == false;
                Debug.Log($"[L09] f1) ResolverCombate(A -> B [trampa]) -> success={resp?.success} code={resp?.code} " +
                          $"{(rechazado ? "✔ [RECHAZADO]" : "✘ [ACEPTADO]")}");
            }
            catch (Exception ex)
            {
                Debug.Log($"[L09] f1) El servidor rechazó la llamada ({ex.GetType().Name}): {ex.Message} [RECHAZADO]");
            }

            // Dejar la defensa de B legítima otra vez.
            await CambiarPerfilAsync(PerfilB);
            await _rivales.PublicarDefensaAsync("B", new[] { "HEROE_GUERRERO" }, 21);

            // f2) A intenta pelear contra su propio playerId.
            await CambiarPerfilAsync(_perfilOriginal);
            try
            {
                var resp = await LlamarResolverAsync(new[] { "HEROE_GUERRERO" }, _idA);
                var rechazado = resp?.success == false;
                Debug.Log($"[L09] f2) ResolverCombate(A -> A mismo) -> success={resp?.success} code={resp?.code} " +
                          $"{(rechazado ? "✔ [RECHAZADO]" : "✘ [ACEPTADO]")}");
            }
            catch (Exception ex)
            {
                Debug.Log($"[L09] f2) El servidor rechazó la llamada ({ex.GetType().Name}): {ex.Message} [RECHAZADO]");
            }
        }

        // ================================================================ g) restaurar

        private async Task PasoG_RestaurarAsync()
        {
            Encabezado("L09 — g) Restaurar el perfil original de A y resumen final");

            await CambiarPerfilAsync(_perfilOriginal, defectoOk: true);
            Debug.Log($"[L09] g) Sesión restaurada al perfil original '{_perfilOriginal}'. PlayerId={_auth.PlayerId}.");

            var inventario = await LeerInventarioAsync();
            Debug.Log($"[L09] g) Inventario de A (Protected): [{string.Join(", ", inventario)}]");
            Debug.Log($"[L09] g) Perfiles usados: A={_idA}, B={_idB}, C={_idC}, D={_idD}.");
        }

        // ================================================================ helpers: perfiles

        /// <summary>
        /// Cambia a un perfil de autenticación: cierra sesión (sin borrar su token), cambia el
        /// perfil local y vuelve a iniciar sesión anónima (reutiliza la sesión persistente de ese
        /// perfil si existe, o crea una nueva la primera vez).
        /// </summary>
        private async Task<bool> CambiarPerfilAsync(string perfil, bool defectoOk = false)
        {
            try
            {
                if (AuthenticationService.Instance.IsSignedIn)
                    AuthenticationService.Instance.SignOut();

                // SwitchProfile exige estado SignedOut; esperar a que el SignOut se propague.
                for (var espera = 0; espera < 5000 && AuthenticationService.Instance.IsSignedIn; espera += 100)
                    await Task.Delay(100);

                AuthenticationService.Instance.SwitchProfile(perfil);

                await _auth.SignInAnonymouslyAsync();

                // Esperar a que el estado de autenticación quede consistente.
                const int maxMs = 15000;
                for (var esperado = 0; esperado < maxMs && !_auth.IsSignedIn; esperado += 250)
                    await Task.Delay(250);

                if (!_auth.IsSignedIn)
                {
                    Debug.LogError($"[L09] No se pudo iniciar sesión en el perfil '{perfil}'.");
                    return false;
                }

                Debug.Log($"[L09] Perfil activo '{perfil}' -> PlayerId {_auth.PlayerId}.");
                return true;
            }
            catch (AuthenticationException ex)
            {
                if (defectoOk)
                    Debug.Log($"[L09] No se pudo cambiar al perfil '{perfil}' ({ex.ErrorCode}): {ex.Message}");
                else
                    Debug.LogError($"[L09] Error de Authentication al cambiar al perfil '{perfil}' ({ex.ErrorCode}): {ex.Message}");
                return false;
            }
            catch (Exception ex)
            {
                if (defectoOk)
                    Debug.Log($"[L09] No se pudo cambiar al perfil '{perfil}': {ex.Message}");
                else
                    Debug.LogError($"[L09] Error al cambiar al perfil '{perfil}': {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Asegura que el jugador actual posee el héroe; si no, lo compra (ComprarHeroe).
        /// </summary>
        private async Task<bool> AsegurarHeroeAsync(string heroe)
        {
            var inventario = await LeerInventarioAsync();
            if (inventario.Contains(heroe))
            {
                Debug.Log($"[L09] {heroe} ya está en el inventario de {_auth.PlayerId}.");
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
                Debug.LogWarning($"[L09] No hay compra conocida para {heroe}.");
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
                Debug.Log($"[L09] Compra de {heroe} ({compra}) -> success={(bool?)resp?["success"]} " +
                          $"code={(string?)resp?["code"]}");
                return ok;
            }
            catch (Exception ex)
            {
                Debug.LogError($"[L09] Falló la compra de {heroe}: {ex.Message}");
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
                Debug.LogWarning($"[L09] No se pudo leer el inventario Protected: {ex.Message}");
            }
            return lista;
        }

        // ================================================================ helpers: combate

        private static async Task<ResultadoCombate> LlamarResolverAsync(string[] heroes, string rivalId)
        {
            return await CloudCodeSdk.Instance.CallModuleEndpointAsync<ResultadoCombate>(
                Modulo, FnResolver, new Dictionary<string, object>
                {
                    ["idOperacion"] = Guid.NewGuid().ToString("N"),
                    ["heroes"] = heroes,
                    ["rivalId"] = rivalId
                });
        }

        // ================================================================ helpers: varios

        private bool EstaListo()
        {
            if (_auth != null)
                return _auth.IsSignedIn && Unity.Services.Core.UnityServices.State ==
                       Unity.Services.Core.ServicesInitializationState.Initialized;
            return AuthenticationService.Instance != null && AuthenticationService.Instance.IsSignedIn;
        }

        private static string Recortar(string s) =>
            string.IsNullOrEmpty(s) ? "(vacío)" : (s.Length > 240 ? s.Substring(0, 240) + "…" : s);

        private static void Encabezado(string titulo) =>
            Debug.Log($"==================== {titulo} ====================");
    }
}
