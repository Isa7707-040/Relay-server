// ══════════════════════════════════════════════════════════════════════
//  JESKO RELAY — Program.cs
//  Ishxonangdagi kompyuterda ishlaydigan kichik relay server.
//  Port: 8090 (Cloudflare tunnel orqali jesko.railcontrol.uz ga chiqadi)
// ══════════════════════════════════════════════════════════════════════

var builder = WebApplication.CreateBuilder(args);

builder.WebHost.UseUrls("http://0.0.0.0:8091");

builder.Services.AddControllers();

// Do'kon serveriga so'rov yuborish uchun HttpClient (30 soniya timeout)
builder.Services.AddHttpClient("relay", client =>
{
    client.Timeout = TimeSpan.FromSeconds(30);
});

builder.Services.AddCors(options =>
    options.AddPolicy("AllowAll", p =>
        p.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader()));

var app = builder.Build();
app.UseCors("AllowAll");
app.MapControllers();

Console.WriteLine("===========================================");
Console.WriteLine("  JESKO RELAY SERVER — port 8090");
Console.WriteLine("  https://jesko.railcontrol.uz orqali ochiq");
Console.WriteLine("===========================================");

app.Run();
