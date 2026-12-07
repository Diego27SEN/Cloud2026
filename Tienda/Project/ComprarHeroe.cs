using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Unity.Services.CloudCode.Apis;
using Unity.Services.CloudCode.Core;
using Unity.Services.CloudCode.Shared;
using Unity.Services.CloudSave.Model;

namespace Tienda;

/// <summary>Compras autoritativas: precio del catálogo y saldo vienen de la nube.</summary>
public sealed class Tienda
{
    private const string SaldosKey = "saldos";
    private const string InventarioKey = "inventario";
    private const string OperacionesKey = "operaciones";

    [CloudCodeFunction("HoraDelServidor")]
    public object HoraDelServidor() => new { utc = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture) };

    [CloudCodeFunction("ComprarHeroe")]
    public async Task<object> ComprarHeroe(
        IExecutionContext context,
        IGameApiClient api,
        string idCompra,
        string idOperacion)
    {
        if (string.IsNullOrWhiteSpace(idCompra) || string.IsNullOrWhiteSpace(idOperacion) || idOperacion.Length > 80)
            return Result(false, "argumentos_invalidos", idOperacion);

        // PlayerId procede de la sesión autenticada. Nunca se acepta del cliente.
        var playerId = context.PlayerId;
        if (string.IsNullOrEmpty(playerId))
            return Result(false, "sesion_requerida", idOperacion);

        var catalogResponse = await api.RemoteConfigSettings.AssignSettingsGetAsync(
            context, context.AccessToken, context.ProjectId, context.EnvironmentId,
            null!, new List<string> { "catalogo_economia" });
        var catalogToken = catalogResponse.Data?.Configs?.Settings?["catalogo_economia"];
        var catalog = ParseCatalog(catalogToken);
        var purchase = catalog?.Compras?.FirstOrDefault(x =>
            string.Equals(x.Id, idCompra, StringComparison.Ordinal));
        if (purchase == null || string.IsNullOrWhiteSpace(purchase.CuestaMoneda) ||
            string.IsNullOrWhiteSpace(purchase.EntregaItem) || purchase.CuestaCantidad < 0)
            return Result(false, "compra_no_disponible", idOperacion);

        // Protected es la fuente de autoridad. Si aún no existe, migra lo previo
        // desde Default una sola vez; no crea saldo inicial si ya había datos.
        var protectedResponse = await api.CloudSaveData.GetProtectedItemsAsync(
            context, context.ServiceToken, context.ProjectId, playerId,
            new List<string> { SaldosKey, InventarioKey, OperacionesKey });
        var protectedItems = protectedResponse.Data?.Results ?? new List<Item>();
        var protectedMap = protectedItems.ToDictionary(x => x.Key, StringComparer.Ordinal);

        if (!protectedMap.ContainsKey(SaldosKey) || !protectedMap.ContainsKey(InventarioKey))
        {
            var defaultsResponse = await api.CloudSaveData.GetItemsAsync(
                context, context.AccessToken, context.ProjectId, playerId,
                new List<string> { SaldosKey, InventarioKey });
            var defaults = defaultsResponse.Data?.Results?.ToDictionary(x => x.Key, StringComparer.Ordinal)
                           ?? new Dictionary<string, Item>();
            var migrationBatch = new List<SetItemBody>();
            if (!protectedMap.ContainsKey(SaldosKey))
                migrationBatch.Add(new SetItemBody(SaldosKey,
                    defaults.TryGetValue(SaldosKey, out var defaultBalances)
                        ? NormalizeBalances(ToToken(defaultBalances.Value))
                        : InitialBalances(catalog)));
            if (!protectedMap.ContainsKey(InventarioKey))
                migrationBatch.Add(new SetItemBody(InventarioKey,
                    defaults.TryGetValue(InventarioKey, out var defaultInventory)
                        ? NormalizeInventory(ToToken(defaultInventory.Value))
                        : new JObject { ["version"] = 1, ["heroes"] = new JArray(), ["objetos"] = new JArray() }));
            await api.CloudSaveData.SetProtectedItemBatchAsync(context, context.ServiceToken,
                context.ProjectId, playerId, new SetItemBatchBody(migrationBatch));

            protectedResponse = await api.CloudSaveData.GetProtectedItemsAsync(
                context, context.ServiceToken, context.ProjectId, playerId,
                new List<string> { SaldosKey, InventarioKey, OperacionesKey });
            protectedItems = protectedResponse.Data?.Results ?? new List<Item>();
            protectedMap = protectedItems.ToDictionary(x => x.Key, StringComparer.Ordinal);
        }

        var balances = NormalizeBalances(ToToken(protectedMap[SaldosKey].Value));
        var inventory = NormalizeInventory(ToToken(protectedMap[InventarioKey].Value));
        var operations = protectedMap.TryGetValue(OperacionesKey, out var opsItem)
            ? ToArray(opsItem.Value)
            : new JArray();

        // Reintento: una operación registrada devuelve el resultado ya aplicado.
        var prior = operations.OfType<JObject>().FirstOrDefault(o =>
            string.Equals((string?)o["id"], idOperacion, StringComparison.Ordinal));
        if (prior != null)
            return new { success = (bool?)prior["success"] ?? true, code = "operacion_repetida", idOperacion,
                item = purchase.EntregaItem, balance = (JObject)balances.DeepClone() };

        var balance = GetBalance(balances, purchase.CuestaMoneda);

        // ---- Evento de LiveOps (Lab 12): descuento autoritativo del servidor ----
        // El precio base viene del catálogo; si hay una campaña activa que descuenta este ítem,
        // el precio final se calcula aquí (nunca en el cliente) antes de validar saldo y cobrar.
        var (evento, _) = await CampanasEvento.LeerAsync(api, context, playerId, esNuevo: false);
        var precioFinal = (int)evento.PrecioConDescuento(purchase.EntregaItem!, purchase.CuestaCantidad);

        if (balance < precioFinal)
            return Result(false, "fondos_insuficientes", idOperacion,
                new { moneda = purchase.CuestaMoneda, disponible = balance, requerido = precioFinal,
                      precioBase = purchase.CuestaCantidad, descuentoAplicado = purchase.CuestaCantidad - precioFinal });

        SetBalance(balances, purchase.CuestaMoneda, balance - precioFinal);
        var collection = purchase.EntregaItem.StartsWith("HEROE_", StringComparison.Ordinal)
            ? (JArray)inventory["heroes"]!
            : (JArray)inventory["objetos"]!;
        collection.Add(purchase.EntregaItem);
        operations.Add(new JObject { ["id"] = idOperacion, ["success"] = true });
        while (operations.Count > 20) operations.RemoveAt(0);

        var batch = new List<SetItemBody>
        {
            new(SaldosKey, balances, protectedMap[SaldosKey].WriteLock),
            new(InventarioKey, inventory, protectedMap[InventarioKey].WriteLock),
            new(OperacionesKey, operations, protectedMap.TryGetValue(OperacionesKey, out opsItem) ? opsItem.WriteLock : null!)
        };
        try
        {
            await api.CloudSaveData.SetProtectedItemBatchAsync(context, context.ServiceToken,
                context.ProjectId, playerId, new SetItemBatchBody(batch));
        }
        catch (ApiException ex) when (ex.Response?.StatusCode == HttpStatusCode.Conflict)
        {
            // Sin relectura y reintento ciego: se evita cobrar dos veces.
            return Result(false, "conflicto_reintentar", idOperacion);
        }

        return new { success = true, code = "compra_exitosa", idOperacion, item = purchase.EntregaItem,
            moneda = purchase.CuestaMoneda, costo = precioFinal, precioBase = purchase.CuestaCantidad,
            descuentoAplicado = purchase.CuestaCantidad - precioFinal, balance = (JObject)balances.DeepClone() };
    }

    private static object Result(bool success, string code, string? operationId, object? details = null) =>
        new { success, code, idOperacion = operationId, details };

    private static JObject ToToken(object? value) => value switch
    {
        JObject j => (JObject)j.DeepClone(),
        JToken t when t is JObject jo => (JObject)jo.DeepClone(),
        string s when !string.IsNullOrWhiteSpace(s) => JObject.Parse(s),
        _ => JObject.FromObject(value ?? new JObject())
    };

    private static JArray ToArray(object? value) => value switch
    {
        JArray array => (JArray)array.DeepClone(),
        string text when !string.IsNullOrWhiteSpace(text) => JArray.Parse(text),
        _ => new JArray()
    };

    private static JObject NormalizeBalances(JObject source)
    {
        // Admite esquemas previos: {ORO:10}, {monedas:[{id,cantidad}]} o similar.
        var currencies = source["monedas"] as JArray;
        if (currencies != null)
        {
            return (JObject)source.DeepClone();
        }
        return (JObject)source.DeepClone();
    }

    private static int GetBalance(JObject balances, string currencyId)
    {
        var currency = (balances["monedas"] as JArray)?.OfType<JObject>()
            .FirstOrDefault(x => string.Equals((string?)x["id"], currencyId, StringComparison.Ordinal));
        return (int?)(currency?["cantidad"] ?? currency?["saldo"] ?? balances[currencyId]) ?? 0;
    }

    private static void SetBalance(JObject balances, string currencyId, int amount)
    {
        var currency = (balances["monedas"] as JArray)?.OfType<JObject>()
            .FirstOrDefault(x => string.Equals((string?)x["id"], currencyId, StringComparison.Ordinal));
        if (currency != null)
        {
            if (currency.Property("cantidad") != null || currency.Property("saldo") == null)
                currency["cantidad"] = amount;
            else
                currency["saldo"] = amount;
        }
        else
        {
            balances[currencyId] = amount;
        }
    }

    private static JObject NormalizeInventory(JObject source)
    {
        var heroes = source["heroes"] as JArray ?? new JArray();
        var objects = source["objetos"] as JArray ?? new JArray();
        if (source["heroes"] == null && source["objetos"] == null && source["items"] is JArray items)
        {
            foreach (var item in items)
                (item.ToString().StartsWith("HEROE_", StringComparison.Ordinal) ? heroes : objects).Add(item.DeepClone());
        }
        return new JObject { ["version"] = 1, ["heroes"] = heroes.DeepClone(), ["objetos"] = objects.DeepClone() };
    }

    private static JObject InitialBalances(Catalog? catalog)
    {
        var currencies = new JArray();
        foreach (var currency in catalog?.Monedas ?? new List<Currency>())
            if (!string.IsNullOrWhiteSpace(currency.Id))
                currencies.Add(new JObject { ["id"] = currency.Id, ["cantidad"] = currency.Inicial });
        return new JObject { ["version"] = 1, ["monedas"] = currencies };
    }

    private static Catalog? ParseCatalog(object? token)
    {
        if (token == null) return null;
        var json = token is JToken jt ? jt.ToString(Formatting.None) : JsonConvert.SerializeObject(token);
        return JsonConvert.DeserializeObject<Catalog>(json);
    }

    private sealed class Catalog { [JsonProperty("compras")] public List<Purchase>? Compras { get; set; } [JsonProperty("monedas")] public List<Currency>? Monedas { get; set; } }
    private sealed class Purchase
    {
        [JsonProperty("id")] public string? Id { get; set; }
        [JsonProperty("cuestaMoneda")] public string? CuestaMoneda { get; set; }
        [JsonProperty("cuestaCantidad")] public int CuestaCantidad { get; set; }
        [JsonProperty("entregaItem")] public string? EntregaItem { get; set; }
    }
    private sealed class Currency { [JsonProperty("id")] public string? Id { get; set; } [JsonProperty("inicial")] public int Inicial { get; set; } }
}
