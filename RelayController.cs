using Microsoft.AspNetCore.Mvc;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

namespace JeskoRelay.Controllers;

// ══════════════════════════════════════════════════════════════════════
//  JESKO RELAY — Long Polling arxitekturasi
//  ─────────────────────────────────────────────────────────────────────
//  MUAMMO: Relay do'kon PC ga qayta ulana OLMAYDI (firewall, NAT, port yopiq)
//  YECHIM: Do'kon PC relay dan SO'ROV KUTIB TURADI (Long Polling)
//
//  Qanday ishlaydi:
//    1) Do'kon PC → GET /relay/poll/{storeId}  (uzoq kutadi, 55 soniya)
//       Agar so'rov kelsa → javob qaytaradi va darhol qayta poll qiladi
//
//    2) Admin telefon → POST /relay/sync/{storeId}
//       Relay so'rovni navbatga qo'yadi va do'kon PC javobini kutadi (30 soniya)
//
//    3) Do'kon PC javob qaytaradi → Relay adminга javobni uzatadi
//
//  Bu klassik "reverse proxy via long polling" — Cloudflare Tunnel ham
//  xuddi shunday ishlaydi, biz faqat oddiyroq versiyasini yozamiz.
// ══════════════════════════════════════════════════════════════════════

public class PendingSyncRequest
{
    public string RequestId { get; set; } = Guid.NewGuid().ToString();
    public string Body { get; set; } = "";
    public TaskCompletionSource<string?> ResponseTcs { get; set; } = new();
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public class StoreInfo
{
    public string StoreId { get; set; } = "";
    public string MachineName { get; set; } = "";
    public DateTime LastSeen { get; set; }
    public bool IsOnline => (DateTime.UtcNow - LastSeen).TotalSeconds < 90;
}

[ApiController]
[Route("relay")]
public class RelayLongPollController : ControllerBase
{
    // Har bir do'kon uchun kutayotgan so'rovlar navbati
    private static readonly ConcurrentDictionary<string, ConcurrentQueue<PendingSyncRequest>> _queues = new();
    // Do'kon info
    private static readonly ConcurrentDictionary<string, StoreInfo> _stores = new();

    private readonly ILogger<RelayLongPollController> _logger;
    public RelayLongPollController(ILogger<RelayLongPollController> logger) => _logger = logger;

    // ──────────────────────────────────────────────────────────
    //  DO'KON PC → RELAY: Navbatdan so'rov olish (Long Poll)
    //  Do'kon PC bu endpointni chaqiradi va javob kutadi.
    //  So'rov kelsa — uni bajarib natijasini yuboradi.
    // ──────────────────────────────────────────────────────────
    [HttpGet("poll/{storeId}")]
    public async Task<IActionResult> Poll(string storeId, CancellationToken ct)
    {
        storeId = storeId.Trim().ToLowerInvariant();

        // Do'kon ni online deb belgilaymiz
        _stores.AddOrUpdate(storeId,
            _ => new StoreInfo { StoreId = storeId, MachineName = Request.Headers["X-Machine"].FirstOrDefault() ?? "", LastSeen = DateTime.UtcNow },
            (_, s) => { s.LastSeen = DateTime.UtcNow; s.MachineName = Request.Headers["X-Machine"].FirstOrDefault() ?? s.MachineName; return s; });

        var queue = _queues.GetOrAdd(storeId, _ => new ConcurrentQueue<PendingSyncRequest>());

        // 55 soniya kutamiz — so'rov kelsa uni qaytaramiz
        var deadline = DateTime.UtcNow.AddSeconds(55);
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            if (queue.TryDequeue(out var pending))
            {
                _logger.LogInformation("[Relay] Do'kon {StoreId} ga so'rov topshirildi: {ReqId}", storeId, pending.RequestId);
                return Ok(new
                {
                    requestId = pending.RequestId,
                    body = pending.Body
                });
            }
            await Task.Delay(300, ct).ConfigureAwait(false);
        }

        // Timeout — hech narsa yo'q, qayta poll qilsin
        return Ok(new { requestId = (string?)null, body = (string?)null });
    }

    // ──────────────────────────────────────────────────────────
    //  DO'KON PC → RELAY: So'rov natijasini qaytarish
    // ──────────────────────────────────────────────────────────
    [HttpPost("respond/{storeId}/{requestId}")]
    public IActionResult Respond(string storeId, string requestId, [FromBody] JsonElement body)
    {
        storeId = storeId.Trim().ToLowerInvariant();

        // Kutayotgan TCS ni topib natijani beramiz
        if (_pendingResponses.TryRemove(requestId, out var tcs))
        {
            tcs.TrySetResult(JsonSerializer.Serialize(body));
            return Ok(new { ok = true });
        }
        return NotFound(new { error = "requestId topilmadi (timeout bo'lgan bo'lishi mumkin)" });
    }

    // TCS larni saqlaymiz (Admin so'rovi → do'kon javobini kutish)
    private static readonly ConcurrentDictionary<string, TaskCompletionSource<string?>> _pendingResponses = new();

    // ──────────────────────────────────────────────────────────
    //  ADMIN TELEFON → RELAY: Sinxron so'rovi
    // ──────────────────────────────────────────────────────────
    [HttpPost("sync/{storeId}")]
    public async Task<IActionResult> ProxySync(string storeId, [FromBody] JsonElement body)
    {
        storeId = storeId.Trim().ToLowerInvariant();

        if (!_stores.TryGetValue(storeId, out var store) || !store.IsOnline)
        {
            return StatusCode(503, new
            {
                error = "offline",
                message = "Do'kon serveri offline. Do'konga borib WiFi da sinxron qiling.",
                hint = "Do'kon PC internet bilan ulangan va server yoniq bo'lishi kerak."
            });
        }

        var queue = _queues.GetOrAdd(storeId, _ => new ConcurrentQueue<PendingSyncRequest>());

        // So'rovni navbatga qo'yamiz
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new PendingSyncRequest
        {
            Body = JsonSerializer.Serialize(body),
            ResponseTcs = tcs
        };
        _pendingResponses[pending.RequestId] = tcs;
        queue.Enqueue(pending);

        _logger.LogInformation("[Relay] Admin so'rovi navbatga qo'yildi: {StoreId} / {ReqId}", storeId, pending.RequestId);

        // Do'kon PC javobini kutamiz (30 soniya)
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            var resultJson = await tcs.Task.WaitAsync(cts.Token);
            if (resultJson == null)
                return StatusCode(503, new { error = "empty_response", message = "Do'kon serveri bo'sh javob berdi." });

            var result = JsonSerializer.Deserialize<JsonElement>(resultJson);
            return Ok(result);
        }
        catch (OperationCanceledException)
        {
            _pendingResponses.TryRemove(pending.RequestId, out _);
            return StatusCode(504, new
            {
                error = "timeout",
                message = "Do'kon serveri 30 soniya ichida javob bermadi.",
                hint = "Do'konga borib WiFi da sinxron qiling."
            });
        }
    }

    // ──────────────────────────────────────────────────────────
    //  STATUS
    // ──────────────────────────────────────────────────────────
    [HttpGet("status")]
    public IActionResult Status() => Ok(_stores.Values.Select(s => new
    {
        storeId = s.StoreId,
        machineName = s.MachineName,
        isOnline = s.IsOnline,
        lastSeen = s.LastSeen
    }));
}
