using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using UnityEngine;
using Unity.Services.CloudSave;
using Unity.Services.CloudSave.Models.Data.Player;
using Unity.Services.CloudCode;

namespace Cloud2026.Services
{
    // --- CLASES DE CLOUD SAVE ---
    [Serializable] public class MonedaSaldo { public string id; public int cantidad; }
    [Serializable] public class SaldosJugador { public int version = 1; public List<MonedaSaldo> monedas = new List<MonedaSaldo>(); }
    [Serializable] public class InventarioJugador { public int version = 1; public List<string> objetos = new List<string>(); public List<string> heroes = new List<string>(); }
    public class UGSEconomiaService : MonoBehaviour
    {
        private const string PendingOperationIdKey = "cloud2026.lab07.pending_operation_id";
        private const string PendingPurchaseIdKey = "cloud2026.lab07.pending_purchase_id";
        public SaldosJugador Saldos { get; private set; }
        public InventarioJugador Inventario { get; private set; }

        public async Task CargarEconomia()
        {
            var datos = await CloudSaveService.Instance.Data.Player.LoadAsync(
                new HashSet<string> { "saldos", "inventario" },
                new LoadOptions(new ProtectedReadAccessClassOptions()));
            // El cliente solo lee datos protegidos. La migración/creación ocurre
            // en Cloud Code; nunca se inicializa saldo desde una escritura local.
            if (datos.TryGetValue("saldos", out var itemSaldos))
            {
                Saldos = itemSaldos.Value.GetAs<SaldosJugador>();
            }
            else
            {
                Saldos = new SaldosJugador();
            }

            if (datos.TryGetValue("inventario", out var itemInv))
            {
                Inventario = itemInv.Value.GetAs<InventarioJugador>();
            }
            else
            {
                Inventario = new InventarioJugador();
            }
        }
        public async Task<bool> RealizarCompra(string idCompra)
        {
            var pendingPurchase = PlayerPrefs.GetString(PendingPurchaseIdKey, string.Empty);
            var operationId = PlayerPrefs.GetString(PendingOperationIdKey, string.Empty);
            if (!string.IsNullOrEmpty(operationId) && pendingPurchase != idCompra)
            {
                Debug.LogWarning("[Economia] Hay una operación pendiente incierta. Reintenta la misma compra para conservar su idempotencia.");
                return false;
            }
            if (string.IsNullOrEmpty(operationId))
            {
                operationId = Guid.NewGuid().ToString("N");
                PlayerPrefs.SetString(PendingOperationIdKey, operationId);
                PlayerPrefs.SetString(PendingPurchaseIdKey, idCompra);
                PlayerPrefs.Save();
            }

            try
            {
                var result = await CloudCodeService.Instance.CallModuleEndpointAsync<CompraServidorRespuesta>(
                    "Tienda", "ComprarHeroe", new Dictionary<string, object>
                    {
                        ["idCompra"] = idCompra,
                        ["idOperacion"] = operationId
                    });
                PlayerPrefs.DeleteKey(PendingOperationIdKey);
                PlayerPrefs.DeleteKey(PendingPurchaseIdKey);
                PlayerPrefs.Save();
                await CargarEconomia();
                if (result?.success != true)
                    Debug.LogWarning($"[Economia] Compra rechazada por Cloud Code: {result?.code ?? "sin respuesta"}.");
                return result?.success == true;
            }
            catch (Exception exception)
            {
                Debug.LogError($"[Economia] Falló la llamada segura a Cloud Code: {exception}");
                return false;
            }
        }

        [Serializable]
        public sealed class CompraServidorRespuesta
        {
        public bool success;
        public string code;
        // Cloud Code can include object-shaped or null `details` values.
        public object details;
        }
        public void ComprarGuerrero()
        {
            Debug.Log("Botón Guerrero presionado. Intentando compra...");
            _ = RealizarCompra("COMPRA_GUERRERO");
        }

        public void ComprarCajaBasica()
        {
            Debug.Log("Botón Caja Básica presionado. Intentando compra...");
            _ = RealizarCompra("COMPRA_CAJA_BASICA");
        }

    }
}
