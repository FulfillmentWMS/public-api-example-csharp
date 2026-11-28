// Copyright 2025-2026 Fulfillment WMS
// Licensed under the Apache License, Version 2.0: http://www.apache.org/licenses/LICENSE-2.0
//
// A console tour of the INSPIRE public REST API. Set INSPIRE_API_KEY to an API key, then run one of:
//
//   dotnet run --project src/InspireExample                      the tour: warehouses, newest orders, one order in full
//   dotnet run --project src/InspireExample -- warehouses
//   dotnet run --project src/InspireExample -- accounts
//   dotnet run --project src/InspireExample -- orders [STATUS]   e.g. orders WAITING_PICK
//   dotnet run --project src/InspireExample -- order ORDER_ID
//   dotnet run --project src/InspireExample -- inventory [ITEMCODE]
//   dotnet run --project src/InspireExample -- tasks

using System.Text.Json.Nodes;
using FulfillmentWms.Examples;

string? key = Environment.GetEnvironmentVariable("INSPIRE_API_KEY");
if (string.IsNullOrWhiteSpace(key))
{
    Console.Error.WriteLine("Set INSPIRE_API_KEY to your INSPIRE API key (Admin › Security › Users › a user › API keys).");
    return 2;
}

using var inspire = InspireClient.FromApiKey(key);
string command = args.Length > 0 ? args[0] : "tour";
string? arg = args.Length > 1 ? args[1] : null;

try
{
    switch (command)
    {
        case "tour": await Tour(); break;
        case "warehouses": await Warehouses(); break;
        case "accounts": await Accounts(); break;
        case "orders": await Orders(arg, 10); break;
        case "order":
            if (arg == null) { Console.Error.WriteLine("order needs an order_id (from the orders list)"); return 2; }
            await Order(arg);
            break;
        case "inventory": await Inventory(arg); break;
        case "tasks": await Tasks(); break;
        default:
            Console.Error.WriteLine("Commands: tour, warehouses, accounts, orders [STATUS], order ORDER_ID, inventory [ITEMCODE], tasks");
            return 2;
    }
    Console.WriteLine();
    Console.WriteLine($"Calls left this minute: {inspire.RateLimitRemaining}");
    return 0;
}
catch (InspireApiException e)
{
    // every refusal says what to do: NoPermission names the permission to ask for, RateLimited when to try again
    Console.Error.WriteLine($"INSPIRE refused the call: {e.Message}");
    return 1;
}

static string S(JsonNode? n) => n?.ToString() ?? "";

// Warehouses, the newest shipping orders, then the first one in full.
async Task Tour()
{
    Console.WriteLine($"INSPIRE at {inspire.ApiBase}");
    Console.WriteLine();
    await Warehouses();
    Console.WriteLine();
    var rows = await Orders(null, 5);
    if (rows.Count > 0)
    {
        Console.WriteLine();
        await Order(S(rows[0]?["order_id"]));
    }
}

// GET /v1/api/pub/lists/facilities/query: the key's user's warehouses.
async Task Warehouses()
{
    var rows = (await inspire.GetAsync("v1/api/pub/lists/facilities/query"))!.AsArray();
    Console.WriteLine($"Warehouses ({rows.Count})");
    foreach (var w in rows) Console.WriteLine($"  {S(w?["code"]),-8} {S(w?["name"]),-30} {S(w?["id"])}");
}

// GET /v1/api/pub/lists/accounts/query: the key's user's client accounts.
async Task Accounts()
{
    var rows = (await inspire.GetAsync("v1/api/pub/lists/accounts/query"))!.AsArray();
    Console.WriteLine($"Client accounts ({rows.Count})");
    foreach (var a in rows) Console.WriteLine($"  {S(a?["code"]),-12} {S(a?["name"]),-30} {S(a?["id"])}");
}

// POST /v1/api/pub/order/orders/query: shipping orders, newest first (a status narrows them).
async Task<JsonArray> Orders(string? status, int limit)
{
    var query = new Dictionary<string, object> { ["limit"] = limit };
    if (status != null) query["statuses"] = new[] { status.ToUpperInvariant() };
    var rows = (await inspire.PostAsync("v1/api/pub/order/orders/query", query))!.AsArray();
    Console.WriteLine($"Shipping orders{(status == null ? "" : " " + status.ToUpperInvariant())}, newest first ({rows.Count})");
    foreach (var o in rows)
    {
        Console.WriteLine($"  {S(o?["trans_number"]),-16} {S(o?["order_number"]),-14} {S(o?["status_name"]),-24} {S(o?["account"]),-18} {S(o?["pieces"])} pcs");
        if (o?["waiting_for"] != null) Console.WriteLine($"                   on hold / issue: {S(o["waiting_for"])}");
    }
    return rows;
}

// GET /v1/api/pub/order/orders/{id}: one order as INSPIRE has it now, lines and packages.
async Task Order(string orderId)
{
    var o = (await inspire.GetAsync($"v1/api/pub/order/orders/{Uri.EscapeDataString(orderId)}"))!;
    Console.WriteLine($"Order {S(o["trans_number"])} ({S(o["order_number"])})");
    Console.WriteLine($"  status:    {S(o["status"])}");
    Console.WriteLine($"  warehouse: {S(o["warehouse"])}");
    Console.WriteLine($"  carrier:   {S(o["carrier"])} {S(o["ship_method"])}");
    if (o["completed_on"] != null) Console.WriteLine($"  shipped:   {S(o["completed_on"])}");
    Console.WriteLine("  lines:");
    foreach (var l in o["lines"]?.AsArray() ?? [])
        Console.WriteLine($"    {S(l?["itemcode"]),-24} ordered {S(l?["ordered"]),-6} shipped {(l?["done"] == null ? "0" : S(l["done"]))}");
    foreach (var p in o["packages"]?.AsArray() ?? [])
        Console.WriteLine($"  package {S(p?["parcelid"])} tracking {S(p?["tracking_code"])}");
}

// POST /v1/api/pub/inv/query: stock summed per item, account and warehouse (an item code narrows it).
async Task Inventory(string? itemcode)
{
    object query = itemcode == null ? new Dictionary<string, object>() : new Dictionary<string, object> { ["itemcode"] = itemcode };
    var rows = (await inspire.PostAsync("v1/api/pub/inv/query", query))!.AsArray();
    Console.WriteLine($"Inventory ({rows.Count} rows)");
    foreach (var r in rows.Take(25))
        Console.WriteLine($"  {S(r?["itemcode"]),-24} {S(r?["internalstatus"]),-12} {S(r?["facility_name"]),-20} {S(r?["qty_pcs_total"]),8} pcs");
    if (rows.Count > 25) Console.WriteLine("  …");
}

// POST /v1/api/pub/mtask/query: warehouse task stops still open.
async Task Tasks()
{
    var rows = (await inspire.PostAsync("v1/api/pub/mtask/query", new Dictionary<string, object>
    {
        ["statuses"] = new[] { "PENDING", "RELEASED_UNASSIGNED", "RELEASED_ASSIGNED", "WORKING" },
        ["limit"] = 20,
    }))!.AsArray();
    Console.WriteLine($"Open warehouse tasks ({rows.Count})");
    foreach (var t in rows)
        Console.WriteLine($"  {S(t?["kind"]),-14} {S(t?["reference"]),-12} {S(t?["status"]),-20} {S(t?["location"]),-12} {S(t?["itemcode"])}");
}
