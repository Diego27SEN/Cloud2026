using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using UnityEngine;
using Unity.Services.Authentication;
using Unity.Services.CloudCode;
using Unity.Services.CloudSave;
using Cloud2026.Core;

namespace Cloud2026.Services
{
    /// <summary>
    /// Batería de pruebas del Laboratorio 07: economía autoritativa de punta a punta.
    ///
    /// Sobre el "modo servidor" (UsarServidor = true): no existe una bandera en el
    /// código porque no hace falta. <see cref="UGSEconomiaService"/> YA es 100% servidor:
    /// no calcula saldo, precio ni recompensa en el cliente; sólo envía la petición a
    /// Cloud Code (módulo Tienda) y relee el resultado desde Cloud Save clase Protected.
    /// Por eso este script no crea un camino local alternativo: eso sería, precisamente,
    /// el agujero de seguridad que el laboratorio busca demostrar que no existe.
    ///
    /// IMPORTANTE — ejecución:
    /// Por defecto estas pruebas NO tocan la red (ejecutarPruebasReales = false): sólo
    /// imprimen en consola el plan y el idOperacion que generarían, para revisar en clase
    /// sin gastar saldo real. Para ejecutarlas de verdad contra UGS, activa la casilla en
    /// el Inspector y dispara el ContextMenu en Play Mode con sesión iniciada.
    ///
    /// Uso en Play Mode:
    ///   - Selecciona el GameObject con este componente (o el GameBootstrap) y usa el menú
    ///     contextual del componente: "Lab07 · Ejecutar todas las pruebas".
    ///   - Otras entradas del menú permiten correr cada bloque por separado.
    /// </summary>
    public sealed class Lab07Pruebas : MonoBehaviour
    {
        [Header("Seguridad de ejecución")]
        [Tooltip("Si es false (por defecto), las pruebas sólo SIMULAN e imprimen en consola lo que harían, sin tocar la red ni gastar saldo real.")]
        [SerializeField] private bool ejecutarPruebasReales = false;

        [Tooltip("Id de compra del catálogo a ejercitar. Debe existir en Remote Config (catalogo_economia). COMPRA_COLOSO cuesta 40 GEMAS, moneda con saldo disponible.")]
        [SerializeField] private string idCompra = "COMPRA_COLOSO";

        private const string Modulo = "Tienda";
        private const string FuncionHora = "HoraDelServidor";
        private const string FuncionCompra = "ComprarHeroe";

        private GameBootstrap _bootstrap;
        private UGSEconomiaService _economia;

        private bool _autoLanzado;

        private void Awake()
        {
            _bootstrap = GetComponent<GameBootstrap>();
            if (_bootstrap == null) _bootstrap = FindFirstObjectByType<GameBootstrap>();

            _economia = GetComponent<UGSEconomiaService>();
            if (_economia == null) _economia = FindFirstObjectByType<UGSEconomiaService>();
        }

        private async void Start()
        {
            // Auto-ejecución en Play Mode cuando el modo REAL está activo: el bootstrap
            // puede tardar en inicializar UGS y hacer login anónimo, así que esperamos
            // a que haya sesión antes de lanzar la batería una sola vez.
            if (!ejecutarPruebasReales || _autoLanzado) return;
            _autoLanzado = true;

            Debug.Log("[Lab07] esperando a que la sesión esté lista para ejecutar las pruebas reales...");
            const int maxEsperaMs = 30000;
            const int pasoMs = 500;
            for (var esperado = 0; esperado < maxEsperaMs && !EstaListo(); esperado += pasoMs)
                await Task.Delay(pasoMs);

            if (!EstaListo())
            {
                Debug.LogError("[Lab07] No se inició sesión en 30 s. Las pruebas reales NO se ejecutaron.");
                return;
            }

            await RunAllAsync();
        }

        // ---------------------------------------------------------------- entradas de menú

        [ContextMenu("Lab07 · Ejecutar todas las pruebas")]
        private void EjecutarTodas() => _ = RunAllAsync();

        [ContextMenu("Lab07 · 1) Hora del servidor")]
        private void EjecutarPaso1() => _ = Paso1HoraDelServidorAsync();

        [ContextMenu("Lab07 · 2) Compra real + relectura Protected")]
        private void EjecutarPaso2() => _ = Paso2CompraRealAsync();

        [ContextMenu("Lab07 · 3) Idempotencia (mismo idOperacion)")]
        private void EjecutarPaso3() => _ = Paso3SoloAsync();

        [ContextMenu("Lab07 · 4) Antitrampa (a, b, c)")]
        private void EjecutarPaso4() => _ = Paso4AntitrampaAsync();

        // ---------------------------------------------------------------- orquestación

        private async Task RunAllAsync()
        {
            Encabezado("EJECUCIÓN COMPLETA DEL LAB 07");
            if (ejecutarPruebasReales)
                Debug.Log("[Lab07] Modo REAL activo: se harán llamadas a UGS y compras reales.");
            else
                Debug.Log("[Lab07] Modo SIMULACIÓN: no se toca la red. Activa 'ejecutarPruebasReales' para ejecutar de verdad.");

            await Paso1HoraDelServidorAsync();
            var idOperacion = await Paso2CompraRealAsync();
            if (!string.IsNullOrEmpty(idOperacion))
                await Paso3IdempotenciaAsync(idOperacion);
            await Paso4AntitrampaAsync();
            Encabezado("FIN DEL LAB 07");
        }

        // ---------------------------------------------------------------- Paso 1: HoraDelServidor

        private async Task Paso1HoraDelServidorAsync()
        {
            Encabezado("PASO 1 · Tienda.HoraDelServidor");
            if (!ejecutarPruebasReales)
            {
                Debug.Log("[Lab07][SIMULADO] Se llamaría a CloudCode CallModuleEndpointAsync(\"Tienda\", \"HoraDelServidor\") y se imprimiría la 'utc' devuelta por el reloj del servidor. No llega ninguna hora desde el cliente.");
                return;
            }

            if (!EstaListo())
            {
                Debug.LogWarning("[Lab07] Sin sesión/servicios listos. Inicia sesión y reintenta el Paso 1.");
                return;
            }

            try
            {
                var resp = await CloudCodeService.Instance.CallModuleEndpointAsync<HoraRespuesta>(
                    Modulo, FuncionHora, new Dictionary<string, object>());
                Debug.Log($"[Lab07] HoraDelServidor -> utc (server): {resp?.utc}");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[Lab07] Falló HoraDelServidor: {ex.Message}");
            }
        }

        // ---------------------------------------------------------------- Paso 2: compra real

        private async Task<string> Paso2CompraRealAsync()
        {
            Encabezado($"PASO 2 · Compra real ({idCompra}) + relectura Protected");
            var idOperacion = Guid.NewGuid().ToString("N");

            if (!ejecutarPruebasReales)
            {
                Debug.Log($"[Lab07][SIMULADO] idOperacion generado = {idOperacion}");
                Debug.Log($"[Lab07][SIMULADO] Se enviaría SOLO {{ idCompra = \"{idCompra}\", idOperacion = \"{idOperacion}\" }} a Tienda.ComprarHeroe. Precio, saldo y PlayerId NO viajan desde el cliente.");
                Debug.Log("[Lab07][SIMULADO] Tras la compra se releerían 'saldos' e 'inventario' desde Cloud Save clase Protected (LoadOptions con ProtectedReadAccessClassOptions).");
                return idOperacion;
            }

            if (!EstaListo())
            {
                Debug.LogWarning("[Lab07] Sin sesión/servicios listos. Inicia sesión y reintenta el Paso 2.");
                return null;
            }

            try
            {
                var args = new Dictionary<string, object>
                {
                    ["idCompra"] = idCompra,
                    ["idOperacion"] = idOperacion
                };
                var resp = await CloudCodeService.Instance.CallModuleEndpointAsync<CompraRespuesta>(
                    Modulo, FuncionCompra, args);
                Debug.Log($"[Lab07] ComprarHeroe -> success={resp?.success} code={resp?.code} item={resp?.item} moneda={resp?.moneda} costo={resp?.costo} idOperacion={resp?.idOperacion ?? idOperacion}");
                Debug.Log($"[Lab07] ComprarHeroe -> balance (server): {resp?.balance?.ToString(Newtonsoft.Json.Formatting.None)}");

                await ReleerProtectedAsync("tras la compra");
                return resp?.success == true ? idOperacion : null;
            }
            catch (Exception ex)
            {
                Debug.LogError($"[Lab07] Falló ComprarHeroe: {ex.Message}");
                return null;
            }
        }

        // ---------------------------------------------------------------- Paso 3: idempotencia

        private async Task Paso3SoloAsync()
        {
            // Ejecución aislada del Paso 3: hace una compra y luego la repite con el mismo idOperacion.
            var id = await Paso2CompraRealAsync();
            if (!string.IsNullOrEmpty(id))
                await Paso3IdempotenciaAsync(id);
        }

        private async Task Paso3IdempotenciaAsync(string idOperacion)
        {
            Encabezado("PASO 3 · Idempotencia (mismo idOperacion, sin recobro)");
            if (!ejecutarPruebasReales)
            {
                Debug.Log($"[Lab07][SIMULADO] Se repetiría ComprarHeroe con el MISMO idOperacion = {idOperacion}. Cloud Code lo detecta en 'operaciones' y responde code='operacion_repetida' (Repetida = true) SIN volver a cobrar ni entregar otra vez.");
                return;
            }

            if (!EstaListo())
            {
                Debug.LogWarning("[Lab07] Sin sesión/servicios listos. No se puede validar idempotencia.");
                return;
            }

            try
            {
                var args = new Dictionary<string, object>
                {
                    ["idCompra"] = idCompra,
                    ["idOperacion"] = idOperacion
                };
                var resp = await CloudCodeService.Instance.CallModuleEndpointAsync<CompraRespuesta>(
                    Modulo, FuncionCompra, args);

                var repetida = string.Equals(resp?.code, "operacion_repetida", StringComparison.Ordinal);
                Debug.Log($"[Lab07] Repetición -> Repetida={repetida} code={resp?.code} idOperacion={idOperacion}");
                if (!repetida)
                    Debug.LogWarning("[Lab07] Se esperaba 'operacion_repetida'. Revisa el registro de operaciones en Cloud Code.");

                await ReleerProtectedAsync("tras el reintento idempotente");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[Lab07] Falló la repetición idempotente: {ex.Message}");
            }
        }

        // ---------------------------------------------------------------- Paso 4: antitrampa

        private async Task Paso4AntitrampaAsync()
        {
            Encabezado("PASO 4 · Pruebas antitrampa");

            // 4a) Parámetros falsos del cliente (precio=0 / saldo=999999 / playerId ajeno).
            if (!ejecutarPruebasReales)
            {
                Debug.Log("[Lab07][SIMULADO] 4a) Se enviarían parámetros extra falsos { precio = 0, saldo = 999999, playerId = \"ajeno\" } junto a la compra. Cloud Code los IGNORA: sólo lee idCompra/idOperacion (validados por esquema) y toma el PlayerId del token de sesión; el precio sale de Remote Config y el saldo de Protected.");
            }
            else
            {
                try
                {
                    var args = new Dictionary<string, object>
                    {
                        ["idCompra"] = idCompra,
                        ["idOperacion"] = Guid.NewGuid().ToString("N"),
                        ["precio"] = 0,
                        ["saldo"] = 999999,
                        ["playerId"] = "ajeno"
                    };
                    var resp = await CloudCodeService.Instance.CallModuleEndpointAsync<CompraRespuesta>(Modulo, FuncionCompra, args);
                    Debug.Log($"[Lab07] 4a) Respuesta con parámetros falsos -> success={resp?.success} code={resp?.code}. El precio/saldo/playerId del cliente no influyen.");
                }
                catch (Exception ex)
                {
                    // Un endpoint que valida el esquema rechazaría los campos extra: también es un resultado válido.
                    Debug.Log($"[Lab07] 4a) El servidor rechazó los parámetros extra ({ex.GetType().Name}): {ex.Message}");
                }
            }

            // 4b) Escribir ORO = 999999 en Default no altera la autoridad (Protected).
            await PruebaEscrituraDefaultAsync();

            // 4c) El SDK cliente no expone escritura de datos Protected.
            PruebaSinEscrituraProtectedEnCliente();
        }

        private async Task PruebaEscrituraDefaultAsync()
        {
            if (!ejecutarPruebasReales)
            {
                Debug.Log("[Lab07][SIMULADO] 4b) Se escribiría saldos.ORO = 999999 en la clase Default del cliente. La lectura autoritativa de Protected NO cambia: el servidor ignora Default una vez que Protected existe, así que el saldo 'tramposo' no tiene efecto sobre las compras.");
                return;
            }

            if (!EstaListo())
            {
                Debug.LogWarning("[Lab07] Sin sesión/servicios listos. No se puede ejecutar 4b.");
                return;
            }

            try
            {
                await CloudSaveService.Instance.Data.Player.SaveAsync(new Dictionary<string, object>
                {
                    ["saldos"] = new Dictionary<string, object>
                    {
                        ["version"] = 1,
                        ["monedas"] = new List<object>
                        {
                            new Dictionary<string, object> { ["id"] = "ORO", ["cantidad"] = 999999 }
                        }
                    }
                });
                Debug.Log("[Lab07] 4b) Escrito saldos.ORO=999999 en Default. Ahora se relee Protected para confirmar que NO cambió:");
                await ReleerProtectedAsync("tras intento de trampa en Default");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[Lab07] 4b) Falló la escritura en Default: {ex.Message}");
            }
        }

        private static void PruebaSinEscrituraProtectedEnCliente()
        {
            var tipo = typeof(CloudSaveService);
            var metodos = tipo.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static);
            var sospechosos = new List<string>();
            foreach (var m in metodos)
            {
                var nombre = m.Name;
                if (nombre.IndexOf("Protected", StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (nombre.IndexOf("Set", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    nombre.IndexOf("Write", StringComparison.OrdinalIgnoreCase) >= 0)
                    sospechosos.Add(m.Name);
            }

            Debug.Log($"[Lab07] 4c) Superficie write de Protected expuesta por el SDK cliente: {(sospechosos.Count == 0 ? "NINGUNA (correcto)." : string.Join(", ", sospechosos))}");
            Debug.Log("[Lab07] 4c) El cliente sólo tiene Data.Player.SaveAsync (clase Default). Escribir Protected exige credenciales de servidor (SetProtectedItemBatchAsync), que sólo Cloud Code posee.");
        }

        // ---------------------------------------------------------------- utilidades

        private async Task ReleerProtectedAsync(string contexto)
        {
            try
            {
                var datos = await CloudSaveService.Instance.Data.Player.LoadAsync(
                    new HashSet<string> { "saldos", "inventario" },
                    new Unity.Services.CloudSave.Models.Data.Player.LoadOptions(
                        new Unity.Services.CloudSave.Models.Data.Player.ProtectedReadAccessClassOptions()));

                if (datos.TryGetValue("saldos", out var s))
                    Debug.Log($"[Lab07] Protected.saldos ({contexto}): {s.Value.GetAsString()}");
                else
                    Debug.LogWarning($"[Lab07] Protected.saldos no existe aún ({contexto}).");

                if (datos.TryGetValue("inventario", out var inv))
                    Debug.Log($"[Lab07] Protected.inventario ({contexto}): {inv.Value.GetAsString()}");
                else
                    Debug.LogWarning($"[Lab07] Protected.inventario no existe aún ({contexto}).");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[Lab07] No se pudo releer Protected ({contexto}): {ex.Message}");
            }
        }

        private bool EstaListo()
        {
            if (_bootstrap != null && _bootstrap.AuthService != null)
                return _bootstrap.AuthService.IsSignedIn && UnityServicesStateOk();

            return AuthenticationService.Instance != null && AuthenticationService.Instance.IsSignedIn;
        }

        private static bool UnityServicesStateOk() =>
            Unity.Services.Core.UnityServices.State == Unity.Services.Core.ServicesInitializationState.Initialized;

        private static void Encabezado(string titulo)
        {
            Debug.Log($"==================== {titulo} ====================");
        }

        [Serializable] private sealed class HoraRespuesta { public string utc; }
        [Serializable]
        private sealed class CompraRespuesta
        {
            // Espejo de la respuesta de Tienda.ComprarHeroe. `details` es polimórfico
            // (objeto o null según el flujo), por eso se recibe como JToken en vez de
            // un tipo fijo: así Newtonsoft no falla al deserializar.
            public bool success;
            public string code;
            public string idOperacion;
            public string item;
            public string moneda;
            public int costo;
            public Newtonsoft.Json.Linq.JToken balance;
            public Newtonsoft.Json.Linq.JToken details;
        }
    }
}
