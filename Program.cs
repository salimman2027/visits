using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using MimeKit;

var builder = WebApplication.CreateBuilder(args);
var app = builder.Build();

// أي خطأ غير متوقع: سجّله وارجع رسالة بدل ما الاتصال يتقفل
app.Use(async (ctx, next) =>
{
    try { await next(); }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Unhandled error on {Path}", ctx.Request.Path);
        if (!ctx.Response.HasStarted)
        {
            ctx.Response.StatusCode = 500;
            await ctx.Response.WriteAsync("Server error: " + ex.GetType().Name + ": " + (ex.Message.Length > 200 ? ex.Message[..200] : ex.Message));
        }
    }
});

var cs = builder.Configuration.GetConnectionString("Default")
         ?? throw new InvalidOperationException("ConnectionStrings:Default is missing");
var accessCode = (builder.Configuration["AccessCode"] ?? "").Trim();

string? initError = null;
// إنشاء الجداول أول تشغيل (لو فشل الموقع يفضل شغال والـ log يوضح السبب)
try
{
    await using var c = new SqlConnection(cs);
    await c.OpenAsync();
    var sql = await File.ReadAllTextAsync(Path.Combine(app.Environment.ContentRootPath, "db", "schema.sql"));
    foreach (var batch in System.Text.RegularExpressions.Regex.Split(sql, @"^\s*GO\s*$", System.Text.RegularExpressions.RegexOptions.Multiline))
    {
        if (string.IsNullOrWhiteSpace(batch)) continue;
        try { await using var cmd = new SqlCommand(batch, c); await cmd.ExecuteNonQueryAsync(); }
        catch (Exception bex) { initError = (initError == null ? "" : initError + " | ") + "schema: " + bex.Message; app.Logger.LogError(bex, "schema batch failed"); }
    }
    // مسح نقاط التتبع الأقدم من ٩٠ يوم
    await using (var purge = new SqlCommand("DELETE FROM dbo.Tracks WHERE T < DATEADD(day,-90,SYSUTCDATETIME())", c)) await purge.ExecuteNonQueryAsync();
    // admin / admin افتراضي. بيتغير لأول مرة من زر "كلمة السر" في الصفحة، وبعدها ما بيتلمسش
    await using var adm = new SqlCommand(@"IF NOT EXISTS (SELECT 1 FROM dbo.Users WHERE Id='admin')
          INSERT dbo.Users(Id,Username,Hash,Role,Active,Changed) VALUES('admin','admin',@h,'admin',1,0)
        ELSE UPDATE dbo.Users SET Hash=@h, Active=1 WHERE Id='admin' AND Changed=0", c);
    adm.Parameters.AddWithValue("@h", HashPw("admin"));
    await adm.ExecuteNonQueryAsync();
}
catch (Exception ex) { initError = ex.GetType().Name + ": " + ex.Message; app.Logger.LogError(ex, "Database init failed"); }

// ===== حسابات وصلاحيات (admin / rep) =====
var key = SHA256.HashData(Encoding.UTF8.GetBytes(cs + accessCode + "fv-token"));
string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
string Un64(string s) { s = s.Replace('-', '+').Replace('_', '/'); return Encoding.UTF8.GetString(Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='))); }
string Sign(string s) => Convert.ToBase64String(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(s))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
var fails = new System.Collections.Concurrent.ConcurrentDictionary<string, (int n, DateTime t)>();

app.MapGet("/api/ping", () => Results.Json(new { ok = true, auth = true, db = initError }));

app.MapPost("/api/login", async (JsonElement b) =>
{
    var u = (Str(b, "u", 100) ?? "").Trim().ToLowerInvariant(); var pw = Str(b, "p", 200) ?? "";
    var co = (Str(b, "c", 40) ?? "").Trim().ToLowerInvariant(); if (co == "") co = "jawda";
    u = co + "|" + u;
    if (fails.TryGetValue(u, out var f) && f.n >= 8 && DateTime.UtcNow - f.t < TimeSpan.FromMinutes(10)) return Results.StatusCode(429);
    await using var c = new SqlConnection(cs); await c.OpenAsync();
    var days = b.ValueKind == JsonValueKind.Object && b.TryGetProperty("remember", out var rm) && rm.ValueKind == JsonValueKind.False ? 1 : 90;
    await using var cmd = new SqlCommand("SELECT u.Id,u.Hash,u.Role,u.RepId,u.Ver,co.Name FROM dbo.Users u JOIN dbo.Companies co ON co.Code=u.Co AND co.Active=1 WHERE u.Co=@t AND u.Username=@u AND u.Active=1", c);
    cmd.Parameters.AddWithValue("@u", u[(co.Length + 1)..]); cmd.Parameters.AddWithValue("@t", co);
    await using var r = await cmd.ExecuteReaderAsync();
    if (await r.ReadAsync() && CheckPw(pw, r.GetString(1)))
    {
        fails.TryRemove(u, out _);
        var pl = r.GetString(0) + "|" + DateTimeOffset.UtcNow.AddDays(days).ToUnixTimeSeconds() + "|" + r.GetInt32(4);
        return Results.Json(new { token = B64(pl) + "." + Sign(pl), role = r.GetString(2), repId = r.IsDBNull(3) ? "" : r.GetString(3), company = co, companyName = r.GetString(5), super = co == "jawda" && r.GetString(2) == "admin" });
    }
    fails.AddOrUpdate(u, (1, DateTime.UtcNow), (_, o) => (o.n + 1, DateTime.UtcNow));
    await Task.Delay(500);
    return Results.Unauthorized();
});

app.Use(async (ctx, next) =>
{
    var path = ctx.Request.Path;
    if (!path.StartsWithSegments("/api") || path == "/api/ping" || path == "/api/login" || path == "/api/forgot" || path == "/api/reset" || path.StartsWithSegments("/api/pub") || path == "/api/mail/google/cb") { await next(); return; }
    try
    {
        var h = ctx.Request.Headers.Authorization.ToString();
        var parts = (h.StartsWith("Bearer ") ? h[7..] : "").Split('.');
        if (parts.Length == 2)
        {
            var pl = Un64(parts[0]); var f = pl.Split('|');
            if (f.Length == 3 && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(Sign(pl)), Encoding.UTF8.GetBytes(parts[1]))
                && long.Parse(f[1]) > DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            {
                await using var c = new SqlConnection(cs); await c.OpenAsync();
                await using var cmd = new SqlCommand("SELECT u.Role,u.RepId,u.Ver,u.Co FROM dbo.Users u JOIN dbo.Companies co ON co.Code=u.Co AND co.Active=1 WHERE u.Id=@i AND u.Active=1", c);
                cmd.Parameters.AddWithValue("@i", f[0]);
                await using var r = await cmd.ExecuteReaderAsync();
                if (await r.ReadAsync() && r.GetInt32(2).ToString() == f[2]) { ctx.Items["uid"] = f[0]; ctx.Items["role"] = r.GetString(0); ctx.Items["rep"] = r.IsDBNull(1) ? "" : r.GetString(1); ctx.Items["t"] = r.GetString(3); await next(); return; }
            }
        }
    }
    catch (FormatException) { }
    catch (OverflowException) { }
    ctx.Response.StatusCode = 401;
});

static string HashPw(string p) { var salt = RandomNumberGenerator.GetBytes(16); return Convert.ToBase64String(salt) + ":" + Convert.ToBase64String(Rfc2898DeriveBytes.Pbkdf2(p, salt, 100000, HashAlgorithmName.SHA256, 32)); }
static bool CheckPw(string p, string s) { var a = s.Split(':'); return a.Length == 2 && CryptographicOperations.FixedTimeEquals(Rfc2898DeriveBytes.Pbkdf2(p, Convert.FromBase64String(a[0]), 100000, HashAlgorithmName.SHA256, 32), Convert.FromBase64String(a[1])); }
static bool IsRep(HttpContext c) => (string?)c.Items["role"] == "rep";
static bool IsMgr(HttpContext c) => (string?)c.Items["role"] == "manager";
static bool NotAdmin(HttpContext c) => (string?)c.Items["role"] != "admin";
// الشركة الحالية (كود). jawda = الشركة الأصلية؛ أي شركة تانية الـ Id بتاعها في الداتابيز بيتحفظ "كود:id" علشان ما يتصادمش
static string Tn(HttpContext c) => (string?)c.Items["t"] ?? "jawda";
static string RowId(HttpContext c, string id) => Tn(c) == "jawda" ? id : Tn(c) + ":" + id;
static bool IsSuper(HttpContext c) => Tn(c) == "jawda" && (string?)c.Items["role"] == "admin";

// أرقام مناديب الفريق (من الإعدادات): المدير بيشوف دول بس
static HashSet<string> MgrTeams(JsonElement root, string me)
{
    // المدير + كل المديرين اللي تابعين له (بأي عمق) + فرقهم
    var mgrs = new HashSet<string> { me };
    if (root.TryGetProperty("branches", out var bs) && bs.ValueKind == JsonValueKind.Array)
        for (var grew = true; grew;)
        {
            grew = false;
            foreach (var b in bs.EnumerateArray())
                if (b.TryGetProperty("parent", out var pa) && pa.GetString() is string ps && mgrs.Contains(ps) && b.TryGetProperty("id", out var bi) && bi.GetString() is string bid && mgrs.Add(bid)) grew = true;
        }
    var set = new HashSet<string>(mgrs);
    if (root.TryGetProperty("teams", out var ts) && ts.ValueKind == JsonValueKind.Array)
        foreach (var t in ts.EnumerateArray())
            if (t.TryGetProperty("mgr", out var m) && m.GetString() is string ms && mgrs.Contains(ms) && t.TryGetProperty("id", out var i) && i.GetString() is string id) set.Add(id);
    return set;
}
static async Task<List<string>> TeamReps(SqlConnection c, string team, string t)
{
    var l = new List<string>();
    await using var cmd = new SqlCommand("SELECT TOP 1 Data FROM dbo.Settings WHERE Co=@t", c);
    cmd.Parameters.AddWithValue("@t", t);
    var d = (await cmd.ExecuteScalarAsync()) as string;
    if (string.IsNullOrEmpty(d) || team == "") return l;
    try
    {
        using var doc = JsonDocument.Parse(d);
        // المدير ممكن يكون مدير فريق (RepId = الفريق) أو مدير مبيعات فرع (RepId = الفرع) وتحته كذا فريق
        var teams = MgrTeams(doc.RootElement, team);
        if (doc.RootElement.TryGetProperty("reps", out var rs) && rs.ValueKind == JsonValueKind.Array)
            foreach (var x in rs.EnumerateArray())
                if (x.TryGetProperty("team", out var tm) && tm.GetString() is string tg && teams.Contains(tg) && x.TryGetProperty("id", out var i) && i.GetString() is string id) l.Add(id);
    }
    catch (JsonException) { }
    return l;
}
static string NKey(string s) => new string(s.Where(ch => !char.IsWhiteSpace(ch)).ToArray()).Replace('أ', 'ا').Replace('إ', 'ا').Replace('آ', 'ا').Replace('ة', 'ه').Replace('ى', 'ي');
static string InList(List<string> ids, SqlCommand cmd)
{
    if (ids.Count == 0) return "(NULL)";
    for (var k = 0; k < ids.Count; k++) cmd.Parameters.AddWithValue("@m" + k, ids[k]);
    return "(" + string.Join(",", ids.Select((_, k) => "@m" + k)) + ")";
}

app.MapGet("/api/users", async (HttpContext ctx) =>
{
    if (NotAdmin(ctx)) return Results.StatusCode(403);
    await using var c = new SqlConnection(cs); await c.OpenAsync();
    await using var cmd = new SqlCommand("SELECT RepId,Username,Active,Email FROM dbo.Users WHERE Role='rep' AND Co=@t", c);
    cmd.Parameters.AddWithValue("@t", Tn(ctx));
    await using var r = await cmd.ExecuteReaderAsync();
    var l = new List<object>();
    while (await r.ReadAsync()) l.Add(new { repId = r.GetString(0), username = r.GetString(1), active = r.GetBoolean(2), email = r.IsDBNull(3) ? "" : r.GetString(3) });
    return Results.Json(l);
});

app.MapPut("/api/users/{repId}", async (HttpContext ctx, string repId, JsonElement b) =>
{
    if (NotAdmin(ctx)) return Results.StatusCode(403);
    var u = (Str(b, "username", 100) ?? "").Trim().ToLowerInvariant(); var pw = Str(b, "password", 200);
    if (u.Length < 3 || (pw != null && pw.Length is > 0 and < 6)) return Results.BadRequest();
    var act = !(b.TryGetProperty("active", out var av) && av.ValueKind == JsonValueKind.False);
    try
    {
        await using var c = new SqlConnection(cs); await c.OpenAsync();
        await using var cmd = new SqlCommand(@"UPDATE dbo.Users SET Username=@u, Active=@a, Hash=ISNULL(@h,Hash), Email=ISNULL(@m,Email) WHERE Id=@i AND Role='rep' AND Co=@t;
            IF @@ROWCOUNT=0 AND @h IS NOT NULL INSERT dbo.Users(Id,Username,Hash,Role,RepId,Active,Email,Co) VALUES(@i,@u,@h,'rep',@r,@a,@m,@t);", c);
        cmd.Parameters.AddWithValue("@u", u); cmd.Parameters.AddWithValue("@a", act); cmd.Parameters.AddWithValue("@i", RowId(ctx, repId)); cmd.Parameters.AddWithValue("@r", repId); cmd.Parameters.AddWithValue("@t", Tn(ctx));
        cmd.Parameters.AddWithValue("@h", string.IsNullOrEmpty(pw) ? DBNull.Value : HashPw(pw));
        var em = (Str(b, "email", 200) ?? "").Trim().ToLowerInvariant();
        cmd.Parameters.AddWithValue("@m", em.Contains('@') ? em : DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
    }
    catch (SqlException ex) when (ex.Number is 2601 or 2627) { return Results.Conflict(); }
    return Results.NoContent();
});

// مدراء الفرق: كل فريق له مدير واحد بيوزر وباسورد
app.MapGet("/api/managers", async (HttpContext ctx) =>
{
    if (NotAdmin(ctx)) return Results.StatusCode(403);
    await using var c = new SqlConnection(cs); await c.OpenAsync();
    await using var cmd = new SqlCommand("SELECT RepId,Username,Active,Email FROM dbo.Users WHERE Role='manager' AND Co=@t", c);
    cmd.Parameters.AddWithValue("@t", Tn(ctx));
    await using var r = await cmd.ExecuteReaderAsync();
    var l = new List<object>();
    while (await r.ReadAsync()) l.Add(new { team = r.GetString(0), username = r.GetString(1), active = r.GetBoolean(2), email = r.IsDBNull(3) ? "" : r.GetString(3) });
    return Results.Json(l);
});

app.MapPut("/api/managers/{team}", async (HttpContext ctx, string team, JsonElement b) =>
{
    if (NotAdmin(ctx) || team.Length is 0 or > 90) return Results.StatusCode(403);
    var u = (Str(b, "username", 100) ?? "").Trim().ToLowerInvariant(); var pw = Str(b, "password", 200);
    if (u.Length < 3 || (pw != null && pw.Length is > 0 and < 6)) return Results.BadRequest();
    var act = !(b.TryGetProperty("active", out var av) && av.ValueKind == JsonValueKind.False);
    try
    {
        await using var c = new SqlConnection(cs); await c.OpenAsync();
        await using var cmd = new SqlCommand(@"UPDATE dbo.Users SET Username=@u, Active=@a, Hash=ISNULL(@h,Hash), Email=ISNULL(@m,Email) WHERE RepId=@t AND Role='manager' AND Co=@tn;
            IF @@ROWCOUNT=0 AND @h IS NOT NULL INSERT dbo.Users(Id,Username,Hash,Role,RepId,Active,Email,Co) VALUES(@i,@u,@h,'manager',@t,@a,@m,@tn);", c);
        cmd.Parameters.AddWithValue("@u", u); cmd.Parameters.AddWithValue("@a", act); cmd.Parameters.AddWithValue("@t", team); cmd.Parameters.AddWithValue("@i", RowId(ctx, "mgr_" + team)); cmd.Parameters.AddWithValue("@tn", Tn(ctx));
        cmd.Parameters.AddWithValue("@h", string.IsNullOrEmpty(pw) ? DBNull.Value : HashPw(pw));
        var em = (Str(b, "email", 200) ?? "").Trim().ToLowerInvariant();
        cmd.Parameters.AddWithValue("@m", em.Contains('@') ? em : DBNull.Value);
        await cmd.ExecuteNonQueryAsync();
    }
    catch (SqlException ex) when (ex.Number is 2601 or 2627) { return Results.Conflict(); }
    return Results.NoContent();
});

// قوالب الرسائل الشخصية: كل مستخدم (مندوب/مدير/أدمن) يحفظ قوالبه هو بس
app.MapGet("/api/me/templates", async (HttpContext ctx) =>
{
    await using var c = new SqlConnection(cs); await c.OpenAsync();
    await using var cmd = new SqlCommand("SELECT Tpl FROM dbo.Users WHERE Id=@i", c);
    cmd.Parameters.AddWithValue("@i", (string?)ctx.Items["uid"] ?? "");
    var tp = (await cmd.ExecuteScalarAsync()) as string;
    return Results.Content(string.IsNullOrWhiteSpace(tp) ? "[]" : tp, "application/json; charset=utf-8");
});

app.MapPut("/api/me/templates", async (HttpContext ctx, JsonElement b) =>
{
    if (b.ValueKind != JsonValueKind.Array || b.GetArrayLength() > 40) return Results.BadRequest();
    var raw = b.GetRawText();
    if (raw.Length > 60000) return Results.BadRequest();
    await using var c = new SqlConnection(cs); await c.OpenAsync();
    await using var cmd = new SqlCommand("UPDATE dbo.Users SET Tpl=@t WHERE Id=@i", c);
    cmd.Parameters.AddWithValue("@t", raw);
    cmd.Parameters.AddWithValue("@i", (string?)ctx.Items["uid"] ?? "");
    await cmd.ExecuteNonQueryAsync();
    return Results.NoContent();
});

app.MapPost("/api/password", async (HttpContext ctx, JsonElement b) =>
{
    var old = Str(b, "old", 200) ?? ""; var nw = Str(b, "new", 200) ?? "";
    if (nw.Length < 6) return Results.BadRequest();
    await using var c = new SqlConnection(cs); await c.OpenAsync();
    await using var q = new SqlCommand("SELECT Hash FROM dbo.Users WHERE Id=@i", c);
    q.Parameters.AddWithValue("@i", (string?)ctx.Items["uid"] ?? "");
    var h = (string?)await q.ExecuteScalarAsync();
    if (h == null || !CheckPw(old, h)) return Results.Unauthorized();
    await using var u = new SqlCommand("UPDATE dbo.Users SET Hash=@h, Changed=1 WHERE Id=@i", c);
    u.Parameters.AddWithValue("@h", HashPw(nw)); u.Parameters.AddWithValue("@i", (string?)ctx.Items["uid"] ?? "");
    await u.ExecuteNonQueryAsync();
    return Results.NoContent();
});

// ===== نسيت كلمة السر: رابط على الإيميل (توكن عشوائي بيتخزن هاش بس، ساعة واحدة، مرة واحدة) =====
var ipHits = new System.Collections.Concurrent.ConcurrentDictionary<string, (int n, DateTime t)>();
bool Limited(HttpContext ctx, string k, int max = 6)
{
    var key = k + (ctx.Connection.RemoteIpAddress?.ToString() ?? "?"); var now = DateTime.UtcNow;
    var v = ipHits.AddOrUpdate(key, (1, now), (_, o) => now - o.t > TimeSpan.FromMinutes(10) ? (1, now) : (o.n + 1, o.t));
    return v.n > max;
}
static string Sha256Hex(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

app.MapPost("/api/forgot", async (HttpContext ctx, JsonElement b) =>
{
    if (Limited(ctx, "f")) return Results.StatusCode(429);
    var cf = builder.Configuration;
    if (string.IsNullOrWhiteSpace(cf["Smtp:Host"])) return Results.Json(new { error = "notenabled" }, statusCode: 501);
    var email = (Str(b, "email", 200) ?? "").Trim().ToLowerInvariant();
    if (email.Contains('@'))
    {
        try
        {
            await using var c = new SqlConnection(cs); await c.OpenAsync();
            await using var q = new SqlCommand("SELECT TOP 1 Id FROM dbo.Users WHERE Email=@e AND Active=1", c);
            q.Parameters.AddWithValue("@e", email);
            var uid = (string?)await q.ExecuteScalarAsync();
            if (uid != null)
            {
                var tok = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
                await using var ins = new SqlCommand("INSERT dbo.PwReset(TokenHash,UserId,Expires) VALUES(@h,@u,DATEADD(hour,1,SYSUTCDATETIME()))", c);
                ins.Parameters.AddWithValue("@h", Sha256Hex(tok)); ins.Parameters.AddWithValue("@u", uid);
                await ins.ExecuteNonQueryAsync();
                var baseUrl = cf["Smtp:BaseUrl"] ?? (ctx.Request.Scheme + "://" + ctx.Request.Host);
                var body = "طلبت استعادة كلمة السر في الزيارات الميدانية.\nاضغط الرابط لتعيين كلمة سر جديدة (صالح لمدة ساعة ويُستخدم مرة واحدة):\n" + baseUrl.TrimEnd('/') + "/?reset=" + tok + "\n\nلو ما طلبتش ده تجاهل الرسالة.";
                using var m = new System.Net.Mail.MailMessage(cf["Smtp:From"] ?? cf["Smtp:User"] ?? "", email, "استعادة كلمة السر", body) { BodyEncoding = Encoding.UTF8, SubjectEncoding = Encoding.UTF8 };
                using var sm = new System.Net.Mail.SmtpClient(cf["Smtp:Host"], int.TryParse(cf["Smtp:Port"], out var port) ? port : 587) { EnableSsl = true, Credentials = new System.Net.NetworkCredential(cf["Smtp:User"], cf["Smtp:Password"]) };
                await sm.SendMailAsync(m);
            }
        }
        catch (Exception ex) { app.Logger.LogError(ex, "forgot-password failed"); }
    }
    return Results.Ok(new { ok = true });
});

app.MapPost("/api/reset", async (HttpContext ctx, JsonElement b) =>
{
    if (Limited(ctx, "r")) return Results.StatusCode(429);
    var tok = Str(b, "token", 200) ?? ""; var pw = Str(b, "password", 200) ?? "";
    if (pw.Length < 6) return Results.BadRequest(new { error = "short" });
    await using var c = new SqlConnection(cs); await c.OpenAsync();
    await using var q = new SqlCommand("UPDATE dbo.PwReset SET Used=1 OUTPUT inserted.UserId WHERE TokenHash=@h AND Used=0 AND Expires>SYSUTCDATETIME()", c);
    q.Parameters.AddWithValue("@h", Sha256Hex(tok));
    var uid = (string?)await q.ExecuteScalarAsync();
    if (uid == null) return Results.BadRequest(new { error = "invalid" });
    await using var u = new SqlCommand("UPDATE dbo.Users SET Hash=@p, Changed=1, Ver=Ver+1 WHERE Id=@i", c);
    u.Parameters.AddWithValue("@p", HashPw(pw)); u.Parameters.AddWithValue("@i", uid);
    await u.ExecuteNonQueryAsync();
    return Results.NoContent();
});

app.MapPost("/api/email", async (HttpContext ctx, JsonElement b) =>
{
    var em = (Str(b, "email", 200) ?? "").Trim().ToLowerInvariant();
    if (!em.Contains('@')) return Results.BadRequest();
    await using var c = new SqlConnection(cs); await c.OpenAsync();
    await using var u = new SqlCommand("UPDATE dbo.Users SET Email=@e WHERE Id=@i", c);
    u.Parameters.AddWithValue("@e", em); u.Parameters.AddWithValue("@i", (string?)ctx.Items["uid"] ?? "");
    await u.ExecuteNonQueryAsync();
    return Results.NoContent();
});

// ===== الذكاء الاصطناعي: المسؤول يختار المزوّد (Claude / ChatGPT / Gemini) ويكتب الـAPI key (متشفّر في قاعدة البيانات) =====
var aiHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
var aiKey = SHA256.HashData(Encoding.UTF8.GetBytes(cs + "fv-ai-key"));
string AiEnc(string s)
{
    var nonce = RandomNumberGenerator.GetBytes(12); var pt = Encoding.UTF8.GetBytes(s); var ct = new byte[pt.Length]; var tag = new byte[16];
    using var g = new AesGcm(aiKey, 16); g.Encrypt(nonce, pt, ct, tag);
    return Convert.ToBase64String(nonce.Concat(tag).Concat(ct).ToArray());
}
string? AiDec(string? s)
{
    if (string.IsNullOrEmpty(s)) return null;
    try { var a = Convert.FromBase64String(s); using var g = new AesGcm(aiKey, 16); var pt = new byte[a.Length - 28]; g.Decrypt(a[..12], a[28..], a[12..28], pt); return Encoding.UTF8.GetString(pt); }
    catch { return null; }
}
async Task<(string prov, string? model, string? key)> AiLoad()
{
    await using var c = new SqlConnection(cs); await c.OpenAsync();
    await using var q = new SqlCommand("SELECT Provider,Model,KeyEnc FROM dbo.AiConfig WHERE Id=1", c);
    await using var r = await q.ExecuteReaderAsync();
    if (!await r.ReadAsync()) return ("claude", null, null);
    return (r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), AiDec(r.IsDBNull(2) ? null : r.GetString(2)));
}

// مسح جماعي: للأدمن فقط وبكود مسح (WipeCode في الإعدادات، الافتراضي 0450)
app.MapPost("/api/wipe", async (HttpContext ctx, JsonElement b) =>
{
    if (NotAdmin(ctx)) return Results.StatusCode(403);
    if (Limited(ctx, "w" + ((string?)ctx.Items["uid"] ?? ""), 10)) return Results.StatusCode(429);
    var want = (builder.Configuration["WipeCode"] ?? "0450").Trim();
    var got = (Str(b, "code", 50) ?? "").Trim();
    if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(want), Encoding.UTF8.GetBytes(got))) { await Task.Delay(500); return Results.StatusCode(403); }
    var what = Str(b, "what", 20);
    await using var c = new SqlConnection(cs); await c.OpenAsync();
    var sql = what == "clients" ? "DELETE FROM dbo.Clients WHERE Co=@t" : what == "visits" ? "DELETE FROM dbo.Visits WHERE Co=@t; DELETE FROM dbo.Plans WHERE Co=@t" : "";
    if (sql == "") return Results.BadRequest();
    await using var cmd = new SqlCommand(sql, c); cmd.Parameters.AddWithValue("@t", Tn(ctx)); await cmd.ExecuteNonQueryAsync();
    return Results.NoContent();
});

// ---------- مكالمات السنترال (قراءة بس): السيرفر بيدخل لوحة السنترال بحساب مراقب ويجيب /api/calls ----------
// الإعدادات (في appsettings.Production.json): Pbx:Url (مثال https://host/calls) و Pbx:User و Pbx:Password
var pbxUrl = (builder.Configuration["Pbx:Url"] ?? "").Trim().TrimEnd('/');
var pbxUser = builder.Configuration["Pbx:User"] ?? "";
var pbxPass = builder.Configuration["Pbx:Password"] ?? "";
var pbxHttp = new HttpClient(new HttpClientHandler { UseCookies = false }) { Timeout = TimeSpan.FromSeconds(25) };
var pbxCookie = "";
var pbxCache = new System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime t, string json)>();
var pbxLock = new SemaphoreSlim(1, 1);

async Task<string> PbxLogin()
{
    using var rq = new HttpRequestMessage(HttpMethod.Post, pbxUrl + "/api/auth/login")
    { Content = new StringContent(JsonSerializer.Serialize(new { username = pbxUser, password = pbxPass, remember = true }), Encoding.UTF8, "application/json") };
    using var rs = await pbxHttp.SendAsync(rq);
    if (!rs.IsSuccessStatusCode || !rs.Headers.TryGetValues("Set-Cookie", out var cks)) return "";
    return string.Join("; ", cks.Select(x => x.Split(';')[0]).Where(x => x.Contains('=')));
}

async Task<string?> PbxCalls(string from, string to)
{
    var ckey = from + "|" + to;
    if (pbxCache.TryGetValue(ckey, out var hit) && DateTime.UtcNow - hit.t < TimeSpan.FromSeconds(60)) return hit.json;
    for (var attempt = 0; attempt < 2; attempt++)
    {
        if (pbxCookie == "")
        {
            await pbxLock.WaitAsync();
            try { if (pbxCookie == "") pbxCookie = await PbxLogin(); } finally { pbxLock.Release(); }
        }
        if (pbxCookie == "") return null;
        using var rq = new HttpRequestMessage(HttpMethod.Get, pbxUrl + "/api/calls?from=" + from + "&to=" + to);
        rq.Headers.Add("Cookie", pbxCookie);
        using var rs = await pbxHttp.SendAsync(rq);
        if ((int)rs.StatusCode == 401) { pbxCookie = ""; continue; }
        if (!rs.IsSuccessStatusCode) return null;
        var j = await rs.Content.ReadAsStringAsync();
        pbxCache[ckey] = (DateTime.UtcNow, j);
        return j;
    }
    return null;
}

app.MapGet("/api/pbx/calls", async (HttpContext ctx, string from, string to) =>
{
    if (pbxUrl == "" || pbxUser == "" || Tn(ctx) != "jawda") return Results.Json(new { enabled = false, calls = Array.Empty<object>() });
    if (!DateTime.TryParseExact(from, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var f)
        || !DateTime.TryParseExact(to, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)
        || t < f || (t - f).TotalDays > 92) return Results.BadRequest();
    if (Limited(ctx, "p" + ((string?)ctx.Items["uid"] ?? ""), 120)) return Results.StatusCode(429);
    // المندوب يشوف مكالمات تحويلته بس، ومدير الفريق تحويلات فريقه، والأدمن الكل
    HashSet<string>? exts = null;
    if (NotAdmin(ctx))
    {
        exts = new HashSet<string>();
        var me = (string?)ctx.Items["rep"] ?? "";
        await using var c = new SqlConnection(cs); await c.OpenAsync();
        await using var cmd = new SqlCommand("SELECT TOP 1 Data FROM dbo.Settings WHERE Co='jawda'", c);
        if ((await cmd.ExecuteScalarAsync()) is string d && d != "")
        {
            try
            {
                using var doc = JsonDocument.Parse(d);
                var myTeams = MgrTeams(doc.RootElement, me);
                if (doc.RootElement.TryGetProperty("reps", out var rs0) && rs0.ValueKind == JsonValueKind.Array)
                    foreach (var x in rs0.EnumerateArray())
                    {
                        var ext = x.TryGetProperty("ext", out var ev) ? ev.ToString().Trim() : "";
                        if (ext == "") continue;
                        var mine = IsMgr(ctx) ? x.TryGetProperty("team", out var tv) && tv.GetString() is string tvs && myTeams.Contains(tvs)
                                              : x.TryGetProperty("id", out var iv) && iv.GetString() == me;
                        if (mine) exts.Add(ext);
                    }
            }
            catch (JsonException) { }
        }
    }
    string? json;
    try { json = await PbxCalls(from, to); }
    catch (Exception) { json = null; }
    if (json == null) return Results.StatusCode(502);
    var list = new List<object>();
    try
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind == JsonValueKind.Array)
            foreach (var x in doc.RootElement.EnumerateArray())
            {
                var ext = x.TryGetProperty("ext", out var ev) ? ev.ToString() : "";
                if (exts != null && !exts.Contains(ext)) continue;
                list.Add(new
                {
                    time = x.TryGetProperty("time", out var tm) ? tm.GetString() : null,
                    ext,
                    dir = x.TryGetProperty("dir", out var dv) ? dv.GetString() : null,
                    status = x.TryGetProperty("status", out var sv) ? sv.GetString() : null,
                    talkSec = x.TryGetProperty("talkSec", out var ts) && ts.ValueKind == JsonValueKind.Number ? ts.GetInt32() : 0,
                    number = x.TryGetProperty("number", out var nv) ? nv.ToString() : ""
                });
            }
    }
    catch (JsonException) { return Results.StatusCode(502); }
    return Results.Json(new { enabled = true, calls = list });
});

app.MapGet("/api/ai/config", async (HttpContext ctx) =>
{
    if (NotAdmin(ctx)) return Results.StatusCode(403);
    var (prov, model, key) = await AiLoad();
    return Results.Json(new { provider = prov, model = model ?? "", hasKey = !string.IsNullOrEmpty(key), last4 = string.IsNullOrEmpty(key) ? "" : key[^Math.Min(4, key.Length)..] });
});

app.MapPut("/api/ai/config", async (HttpContext ctx, JsonElement b) =>
{
    if (!IsSuper(ctx)) return Results.StatusCode(403);
    var prov = (Str(b, "provider", 20) ?? "claude").ToLowerInvariant();
    if (prov is not ("claude" or "openai" or "gemini")) return Results.BadRequest();
    var model = (Str(b, "model", 100) ?? "").Trim(); var key = (Str(b, "apiKey", 400) ?? "").Trim();
    await using var c = new SqlConnection(cs); await c.OpenAsync();
    await using var u = new SqlCommand(@"IF EXISTS (SELECT 1 FROM dbo.AiConfig WHERE Id=1)
        UPDATE dbo.AiConfig SET Provider=@p, Model=@m, KeyEnc=ISNULL(@k,KeyEnc) WHERE Id=1
      ELSE INSERT dbo.AiConfig(Id,Provider,Model,KeyEnc) VALUES(1,@p,@m,@k)", c);
    u.Parameters.AddWithValue("@p", prov); u.Parameters.AddWithValue("@m", string.IsNullOrEmpty(model) ? DBNull.Value : model);
    u.Parameters.AddWithValue("@k", string.IsNullOrEmpty(key) ? DBNull.Value : AiEnc(key));
    await u.ExecuteNonQueryAsync();
    return Results.NoContent();
});

app.MapPost("/api/ai/visit", async (HttpContext ctx, JsonElement b) =>
{
    var (prov, model, key) = await AiLoad();
    if (string.IsNullOrWhiteSpace(key)) return Results.Json(new { error = "notenabled" }, statusCode: 501);
    if (Limited(ctx, "a" + ((string?)ctx.Items["uid"] ?? ""), 60)) return Results.StatusCode(429);
    var text = (Str(b, "text", 4000) ?? "").Trim();
    if (text.Length < 5) return Results.BadRequest();
    var today = Str(b, "today", 20) ?? DateTime.UtcNow.ToString("yyyy-MM-dd");
    const string sys = "أنت مساعد لمندوب مبيعات ميداني. هتاخد ملاحظات زيارة بالعربي (لهجة مصرية أو سعودية) وترجّع JSON فقط بدون أي كلام تاني بالمفاتيح: " +
        "outcome (واحدة بالظبط من: فرصة مفتوحة | تحتاج تأهيل | مغلقة), priority (عالية | متوسطة | منخفضة | فاضي لو مش واضح), " +
        "next_step (الخطوة الجاية مختصرة بالعربي أو فاضي), next_date (YYYY-MM-DD أو فاضي — احسب التواريخ النسبية زي «بعد أسبوع» أو «يوم الخميس» من تاريخ النهارده، والأسبوع بيبدأ الأحد), " +
        "next_time (HH:MM بنظام 24 ساعة أو فاضي), meeting_confirmed (true لو اتفق على موعد/اجتماع مؤكد), summary (جملة واحدة تلخّص الزيارة). متخترعش معلومات مش موجودة في الملاحظات.";
    var user = "تاريخ النهارده: " + today + "\nملاحظات الزيارة:\n" + text;
    HttpRequestMessage rq; Func<JsonElement, string?> pick;
    if (prov == "openai")
    {
        rq = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/chat/completions") { Content = new StringContent(JsonSerializer.Serialize(new { model = model ?? "gpt-4o-mini", response_format = new { type = "json_object" }, messages = new object[] { new { role = "system", content = sys }, new { role = "user", content = user } } }), Encoding.UTF8, "application/json") };
        rq.Headers.Add("Authorization", "Bearer " + key);
        pick = e => e.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString();
    }
    else if (prov == "gemini")
    {
        rq = new HttpRequestMessage(HttpMethod.Post, "https://generativelanguage.googleapis.com/v1beta/models/" + Uri.EscapeDataString(model ?? "gemini-2.5-flash") + ":generateContent") { Content = new StringContent(JsonSerializer.Serialize(new { systemInstruction = new { parts = new[] { new { text = sys } } }, contents = new[] { new { role = "user", parts = new[] { new { text = user } } } }, generationConfig = new { responseMimeType = "application/json" } }), Encoding.UTF8, "application/json") };
        rq.Headers.Add("x-goog-api-key", key);
        pick = e => e.GetProperty("candidates")[0].GetProperty("content").GetProperty("parts")[0].GetProperty("text").GetString();
    }
    else
    {
        rq = new HttpRequestMessage(HttpMethod.Post, "https://api.anthropic.com/v1/messages") { Content = new StringContent(JsonSerializer.Serialize(new { model = model ?? "claude-haiku-5-5", max_tokens = 500, system = sys, messages = new[] { new { role = "user", content = user } } }), Encoding.UTF8, "application/json") };
        rq.Headers.Add("x-api-key", key); rq.Headers.Add("anthropic-version", "2023-06-01");
        pick = e => e.GetProperty("content")[0].GetProperty("text").GetString();
    }
    try
    {
        using var rs = await aiHttp.SendAsync(rq);
        var body = await rs.Content.ReadAsStringAsync();
        if (!rs.IsSuccessStatusCode) { app.Logger.LogError("AI {Prov} error {Code}: {Body}", prov, (int)rs.StatusCode, body.Length > 300 ? body[..300] : body); return Results.Json(new { error = "provider", status = (int)rs.StatusCode }, statusCode: 502); }
        using var doc = JsonDocument.Parse(body);
        var t = pick(doc.RootElement) ?? "";
        var i = t.IndexOf('{'); var j = t.LastIndexOf('}');
        if (i < 0 || j < i) return Results.StatusCode(502);
        return Results.Content(t.Substring(i, j - i + 1), "application/json");
    }
    catch (Exception ex) { app.Logger.LogError(ex, "AI call failed"); return Results.StatusCode(502); }
});

// تقييم أهمية العملاء بالذكاء الاصطناعي (دفعات صغيرة من المتصفح)
app.MapPost("/api/ai/score", async (HttpContext ctx, JsonElement b) =>
{
    if (NotAdmin(ctx)) return Results.StatusCode(403);
    var (prov, model, key) = await AiLoad();
    if (string.IsNullOrWhiteSpace(key)) return Results.Json(new { error = "notenabled" }, statusCode: 501);
    if (Limited(ctx, "s" + ((string?)ctx.Items["uid"] ?? ""), 120)) return Results.StatusCode(429);
    if (!b.TryGetProperty("clients", out var arr) || arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() == 0 || arr.GetArrayLength() > 20) return Results.BadRequest();
    var lines = new List<string>();
    foreach (var c in arr.EnumerateArray())
        lines.Add(JsonSerializer.Serialize(new { id = Str(c, "id", 40), name = Str(c, "name", 120), sector = Str(c, "sector", 80), title = Str(c, "title", 60), notes = Str(c, "notes", 900), update = Str(c, "update", 500), next = Str(c, "next", 200), lastVisit = Str(c, "lastVisit", 12), phone = !string.IsNullOrEmpty(Str(c, "phone", 30)) }));
    var ctxTxt = (Str(b, "context", 400) ?? "").Trim();
    const string sys = "أنت محلل مبيعات. هتاخد قايمة عملاء مصانع وشركات مع ملاحظات زيارات مندوب مبيعات ميداني، وتقيّم أهمية كل عميل كفرصة بيع. " +
        "ارجع JSON فقط بالشكل {\"items\":[{\"id\":\"...\",\"score\":0-100,\"level\":\"high|mid|low\",\"reason\":\"سبب مختصر بالعربي في جملة واحدة\"}]} بنفس id اللي اتبعت. " +
        "معايير الدرجة: ارفع الدرجة لو في موعد أو ديمو أو عرض سعر، أو مقابلة صاحب القرار، أو مشكلة واضحة في النظام الحالي، أو ميزانية أو خطة قريبة، أو مصنع كبير. " +
        "اخفضها لو العميل مقفول أو راضي عن نظامه أو دفع لنظام تاني حديثًا أو مفيش نية أو مفيش جهة اتصال. high من 70 فوق، mid من 40 لـ 69، low تحت 40. متخترعش معلومات مش في البيانات.";
    var user = (ctxTxt == "" ? "" : "سياق المنتج اللي بنبيعه: " + ctxTxt + "\n") + "العملاء (سطر JSON لكل عميل):\n" + string.Join("\n", lines);
    HttpRequestMessage rq; Func<JsonElement, string?> pick;
    if (prov == "openai")
    {
        rq = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/chat/completions") { Content = new StringContent(JsonSerializer.Serialize(new { model = model ?? "gpt-4o-mini", response_format = new { type = "json_object" }, messages = new object[] { new { role = "system", content = sys }, new { role = "user", content = user } } }), Encoding.UTF8, "application/json") };
        rq.Headers.Add("Authorization", "Bearer " + key);
        pick = e => e.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString();
    }
    else if (prov == "gemini")
    {
        rq = new HttpRequestMessage(HttpMethod.Post, "https://generativelanguage.googleapis.com/v1beta/models/" + Uri.EscapeDataString(model ?? "gemini-2.5-flash") + ":generateContent") { Content = new StringContent(JsonSerializer.Serialize(new { systemInstruction = new { parts = new[] { new { text = sys } } }, contents = new[] { new { role = "user", parts = new[] { new { text = user } } } }, generationConfig = new { responseMimeType = "application/json" } }), Encoding.UTF8, "application/json") };
        rq.Headers.Add("x-goog-api-key", key);
        pick = e => e.GetProperty("candidates")[0].GetProperty("content").GetProperty("parts")[0].GetProperty("text").GetString();
    }
    else
    {
        rq = new HttpRequestMessage(HttpMethod.Post, "https://api.anthropic.com/v1/messages") { Content = new StringContent(JsonSerializer.Serialize(new { model = model ?? "claude-haiku-5-5", max_tokens = 3000, system = sys, messages = new[] { new { role = "user", content = user } } }), Encoding.UTF8, "application/json") };
        rq.Headers.Add("x-api-key", key); rq.Headers.Add("anthropic-version", "2023-06-01");
        pick = e => e.GetProperty("content")[0].GetProperty("text").GetString();
    }
    try
    {
        using var scoreHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(90) };
        using var rs = await scoreHttp.SendAsync(rq);
        var body = await rs.Content.ReadAsStringAsync();
        if (!rs.IsSuccessStatusCode) { app.Logger.LogError("AI score {Prov} error {Code}: {Body}", prov, (int)rs.StatusCode, body.Length > 300 ? body[..300] : body); return Results.Json(new { error = "provider", status = (int)rs.StatusCode }, statusCode: 502); }
        using var doc = JsonDocument.Parse(body);
        var t = pick(doc.RootElement) ?? "";
        var i = t.IndexOf('{'); var j = t.LastIndexOf('}');
        if (i < 0 || j < i) return Results.StatusCode(502);
        return Results.Content(t.Substring(i, j - i + 1), "application/json");
    }
    catch (Exception ex) { app.Logger.LogError(ex, "AI score failed"); return Results.StatusCode(502); }
});

static double? Num(JsonElement e, string name) =>
    e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

// المندوب بيبعت موقعه (التتبع للمناديب بس)
app.MapPost("/api/track", async (HttpContext ctx, JsonElement b) =>
{
    if (!IsRep(ctx)) return Results.NoContent();
    var rep = (string?)ctx.Items["rep"] ?? "";
    var lat = Num(b, "lat"); var lng = Num(b, "lng");
    if (rep == "" || lat is null || lng is null || Math.Abs(lat.Value) > 90 || Math.Abs(lng.Value) > 180) return Results.BadRequest();
    await using var c = new SqlConnection(cs); await c.OpenAsync();
    await using var cmd = new SqlCommand("INSERT dbo.Tracks(Rep,Lat,Lng,Acc,Speed,Co) VALUES(@r,@a,@o,@c,@s,@t)", c);
    cmd.Parameters.AddWithValue("@t", Tn(ctx));
    cmd.Parameters.AddWithValue("@r", rep); cmd.Parameters.AddWithValue("@a", lat.Value); cmd.Parameters.AddWithValue("@o", lng.Value);
    cmd.Parameters.AddWithValue("@c", (object?)Num(b, "acc") ?? DBNull.Value);
    cmd.Parameters.AddWithValue("@s", (object?)Num(b, "speed") ?? DBNull.Value);
    await cmd.ExecuteNonQueryAsync();
    return Results.NoContent();
});

// المشرف بيقرأ خط السير (من/إلى بتوقيت UTC)
app.MapGet("/api/track", async (HttpContext ctx, string from, string to) =>
{
    if (IsRep(ctx)) return Results.StatusCode(403);
    List<string>? mine = null;
    if (IsMgr(ctx)) { await using var cm = new SqlConnection(cs); await cm.OpenAsync(); mine = await TeamReps(cm, (string?)ctx.Items["rep"] ?? "", Tn(ctx)); }
    const DateTimeStyles st = DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal;
    if (!DateTime.TryParse(from, CultureInfo.InvariantCulture, st, out var f) || !DateTime.TryParse(to, CultureInfo.InvariantCulture, st, out var t)) return Results.BadRequest();
    await using var c = new SqlConnection(cs); await c.OpenAsync();
    await using var cmd = new SqlCommand("SELECT TOP 20000 Rep,T,Lat,Lng,Speed FROM dbo.Tracks WHERE T>=@f AND T<@t AND Co=@tn" + (mine == null ? "" : " AND Rep IN @@IN@@") + " ORDER BY T", c);
    cmd.Parameters.AddWithValue("@f", f); cmd.Parameters.AddWithValue("@t", t); cmd.Parameters.AddWithValue("@tn", Tn(ctx));
    if (mine != null) cmd.CommandText = cmd.CommandText.Replace("@@IN@@", InList(mine, cmd));
    await using var r = await cmd.ExecuteReaderAsync();
    var l = new List<object>();
    while (await r.ReadAsync()) l.Add(new { rep = r.GetString(0), t = DateTime.SpecifyKind(r.GetDateTime(1), DateTimeKind.Utc).ToString("o"), lat = r.GetDouble(2), lng = r.GetDouble(3), speed = r.IsDBNull(4) ? (double?)null : r.GetDouble(4) });
    return Results.Json(l);
});

// أعمدة مفهرسة لكل جدول: (اسم العمود، اسم الحقل في JSON، النوع، الطول)
var map = new Dictionary<string, (string Table, (string Col, string Json, bool IsDate, int Len)[] Cols)>
{
    ["clients"]  = ("Clients",  new[] { ("Name","name",false,200), ("Phone","phone",false,50), ("Sector","sector",false,100), ("Size","size",false,50) }),
    ["plans"]    = ("Plans",    new[] { ("Rep","rep",false,100), ("PlanDate","date",true,0) }),
    ["visits"]   = ("Visits",   new[] { ("Rep","rep",false,100), ("VisitDate","date",true,0), ("ClientId","cid",false,100), ("Status","status",false,30) }),
    ["settings"] = ("Settings", Array.Empty<(string, string, bool, int)>()),
};

static string? Str(JsonElement e, string name, int len) =>
    e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
        ? (v.GetString() is { } s ? (s.Length > len ? s[..len] : s) : null) : null;

static DateTime? Dt(JsonElement e, string name) =>
    e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
    && DateTime.TryParseExact(v.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

// بنجمع الـ JSON مباشرة من عمود Data. المندوب بياخد خطته وزياراته بس، والإعدادات من غير الإيميل والـ webhook
static async Task<string> ReadJson(SqlConnection c, string sql, string? rep = null, string co = "jawda")
{
    var sb = new StringBuilder("[");
    await using var cmd = new SqlCommand(sql, c);
    if (rep != null) cmd.Parameters.AddWithValue("@r", rep);
    cmd.Parameters.AddWithValue("@co", co);
    await using var r = await cmd.ExecuteReaderAsync();
    var first = true;
    while (await r.ReadAsync()) { if (!first) sb.Append(','); first = false; sb.Append(r.GetString(0)); }
    return sb.Append(']').ToString();
}

app.MapGet("/api/data", async (HttpContext ctx) =>
{
    var rep = IsRep(ctx) ? (string?)ctx.Items["rep"] ?? "" : null;
    var co = Tn(ctx);
    var w = rep == null ? " WHERE Co=@co" : " WHERE Co=@co AND Rep=@r";
    await using var c = new SqlConnection(cs);
    await c.OpenAsync();
    string clients, plans, visits, settings;
    if (IsMgr(ctx))
    {
        var team = (string?)ctx.Items["rep"] ?? "";
        var ids = await TeamReps(c, team, Tn(ctx));
        async Task<string> Mine(string tbl, string col = "Rep")
        {
            var q = new SqlCommand("", c); q.CommandText = "SELECT Data FROM dbo." + tbl + " WHERE Co=@co AND " + col + " IN " + InList(ids, q); q.Parameters.AddWithValue("@co", co);
            await using var rd = await q.ExecuteReaderAsync();
            var sb = new StringBuilder("["); var first = true;
            while (await rd.ReadAsync()) { if (!first) sb.Append(','); first = false; sb.Append(rd.GetString(0)); }
            return sb.Append(']').ToString();
        }
        plans = await Mine("Plans"); visits = await Mine("Visits");
        // عملاء الفريق: اللي صاحبهم مندوب من الفريق، أو اللي مندوب من الفريق زارهم
        {
            var q = new SqlCommand("", c); var lst = InList(ids, q);
            q.CommandText = "SELECT Data FROM dbo.Clients WHERE Co=@co AND (JSON_VALUE(Data,'$.owner') IN " + lst +
                " OR JSON_VALUE(Data,'$.id') IN (SELECT JSON_VALUE(Data,'$.cid') FROM dbo.Visits WHERE Co=@co AND Rep IN " + lst + "))"; q.Parameters.AddWithValue("@co", co);
            await using var rd = await q.ExecuteReaderAsync();
            var sb = new StringBuilder("["); var first = true;
            while (await rd.ReadAsync()) { if (!first) sb.Append(','); first = false; sb.Append(rd.GetString(0)); }
            clients = sb.Append(']').ToString();
        }
        var st0 = await ReadJson(c, "SELECT Data FROM dbo.Settings WHERE Co=@co", null, co);
        settings = "null";
        if (st0.Length > 2)
        {
            try
            {
                var node = System.Text.Json.Nodes.JsonNode.Parse(st0[1..^1]) as System.Text.Json.Nodes.JsonObject;
                if (node != null)
                {
                    node["hook"] = ""; node["to"] = "";
                    var rr = new System.Text.Json.Nodes.JsonArray();
                    if (node["reps"] is System.Text.Json.Nodes.JsonArray ra) foreach (var x in ra) if (x != null && x["team"]?.GetValue<string>() == team) rr.Add(x.DeepClone());
                    node["reps"] = rr;
                    var tt = new System.Text.Json.Nodes.JsonArray();
                    if (node["teams"] is System.Text.Json.Nodes.JsonArray ta) foreach (var x in ta) if (x != null && x["id"]?.GetValue<string>() == team) tt.Add(x.DeepClone());
                    node["teams"] = tt;
                    settings = node.ToJsonString();
                }
            }
            catch (Exception) { }
        }
    }
    else
    {
        clients = rep == null ? await ReadJson(c, "SELECT Data FROM dbo.Clients WHERE Co=@co", null, co)
                              : await ReadJson(c, "SELECT Data FROM dbo.Clients WHERE Co=@co AND (JSON_VALUE(Data,'$.owner')=@r OR JSON_VALUE(Data,'$.id') IN (SELECT JSON_VALUE(Data,'$.cid') FROM dbo.Visits WHERE Co=@co AND Rep=@r))", rep, co);
        plans = await ReadJson(c, "SELECT Data FROM dbo.Plans" + w, rep, co);
        visits = await ReadJson(c, "SELECT Data FROM dbo.Visits" + w, rep, co);
        var st = await ReadJson(c, rep == null ? "SELECT Data FROM dbo.Settings WHERE Co=@co" : "SELECT JSON_MODIFY(JSON_MODIFY(Data,'$.hook',''),'$.to','') FROM dbo.Settings WHERE Co=@co", null, co);
        settings = st.Length > 2 ? st[1..^1] : "null";
    }
    return Results.Content("{\"clients\":" + clients + ",\"plans\":" + plans + ",\"visits\":" + visits + ",\"settings\":" + settings + "}", "application/json; charset=utf-8");
});

// بصمة خفيفة: الواجهة بتسأل عليها كل ١٥ ثانية ولو اتغيرت تسحب البيانات
app.MapGet("/api/stamp", async (HttpContext ctx) =>
{
    await using var c = new SqlConnection(cs);
    await c.OpenAsync();
    var parts = new List<string>();
    foreach (var t in new[] { "Clients", "Plans", "Visits", "Settings" })
    {
        await using var cmd = new SqlCommand($"SELECT CONCAT(COUNT(*),'/',CONVERT(varchar(30),MAX(Updated),126)) FROM dbo.{t} WHERE Co=@co", c);
        cmd.Parameters.AddWithValue("@co", Tn(ctx));
        parts.Add((await cmd.ExecuteScalarAsync())?.ToString() ?? "");
    }
    return Results.Json(new { stamp = string.Join("|", parts) });
});

// حفظ (إضافة أو تعديل)
app.MapPut("/api/{col}/{id}", async (HttpContext ctx, string col, string id, JsonElement body) =>
{
    if (!map.TryGetValue(col, out var m) || id.Length is 0 or > 100 || RowId(ctx, id).Length > 100) return Results.BadRequest();
    var co = Tn(ctx); var rid = RowId(ctx, id);
    if (IsMgr(ctx))
    {
        // مدير الفريق: زيارات وخطط وعملاء مناديب فريقه بس (منها استيراد الإكسيل)
        if (col is not ("plans" or "visits" or "clients")) return Results.StatusCode(403);
        await using var cm = new SqlConnection(cs); await cm.OpenAsync();
        var okIds = await TeamReps(cm, (string?)ctx.Items["rep"] ?? "", Tn(ctx));
        if (col != "clients" && !okIds.Contains(Str(body, "rep", 100) ?? "\u0001")) return Results.StatusCode(403);
        if (col == "clients" && !okIds.Contains(Str(body, "owner", 100) ?? "\u0001"))
        {
            // مسموح يعدّل حالة عميل صاحبه برة الفريق، بشرط إن مندوب من الفريق زاره
            await using var vc = new SqlCommand("", cm); var vl = InList(okIds, vc);
            vc.CommandText = "SELECT COUNT(*) FROM dbo.Visits WHERE Co=@co AND JSON_VALUE(Data,'$.cid')=@i AND Rep IN " + vl;
            vc.Parameters.AddWithValue("@i", id); vc.Parameters.AddWithValue("@co", co);
            if ((int)(await vc.ExecuteScalarAsync() ?? 0) == 0) return Results.StatusCode(403);
        }
        if (col == "clients")
        {
            // عميل موجود لازم يكون أصلاً تبع الفريق، علشان المدير ما ياخدش عميل مندوب من فريق تاني
            await using var oc = new SqlCommand("", cm); var lst = InList(okIds, oc);
            oc.CommandText = "SELECT JSON_VALUE(Data,'$.owner'), (SELECT COUNT(*) FROM dbo.Visits WHERE Co=@co AND JSON_VALUE(Data,'$.cid')=@i AND Rep IN " + lst + ") FROM dbo.Clients WHERE Id=@ri AND Co=@co";
            oc.Parameters.AddWithValue("@i", id); oc.Parameters.AddWithValue("@ri", rid); oc.Parameters.AddWithValue("@co", co);
            await using var orr = await oc.ExecuteReaderAsync();
            if (await orr.ReadAsync() && !orr.IsDBNull(0) && orr.GetString(0) != "" && !okIds.Contains(orr.GetString(0)) && orr.GetInt32(1) == 0) return Results.StatusCode(403);
        }
    }
    if (IsRep(ctx) && col == "clients" && Str(body, "owner", 100) != (string?)ctx.Items["rep"])
    {
        // المندوب يعدّل بيانات/حالة عميل زاره حتى لو صاحبه مندوب تاني، بشرط ما يغيّرش صاحب العميل
        var me = (string?)ctx.Items["rep"] ?? "\u0001";
        await using var cr = new SqlConnection(cs); await cr.OpenAsync();
        await using var oc = new SqlCommand("SELECT ISNULL(JSON_VALUE(Data,'$.owner'),''), (SELECT COUNT(*) FROM dbo.Visits WHERE Co=@co AND JSON_VALUE(Data,'$.cid')=@i AND Rep=@me) FROM dbo.Clients WHERE Id=@ri AND Co=@co", cr);
        oc.Parameters.AddWithValue("@i", id); oc.Parameters.AddWithValue("@ri", rid); oc.Parameters.AddWithValue("@co", co); oc.Parameters.AddWithValue("@me", me);
        await using var orr = await oc.ExecuteReaderAsync();
        if (!await orr.ReadAsync() || orr.GetInt32(1) == 0 || orr.GetString(0) != (Str(body, "owner", 100) ?? "")) return Results.StatusCode(403);
    }
    if (IsRep(ctx) && (col == "settings" || (col is "plans" or "visits" && Str(body, "rep", 100) != (string?)ctx.Items["rep"]))) return Results.StatusCode(403);
    if (col == "clients")
    {
        // منع التكرار: عميل جديد (Id مش موجود) بنفس الاسم أو نفس آخر 9 أرقام في التليفون = موجود في الداتابيز → 409
        var nm = NKey(Str(body, "name", 200) ?? "");
        var pd = new string((Str(body, "phone", 50) ?? "").Where(char.IsDigit).ToArray());
        var p9 = pd.Length >= 7 ? pd[^Math.Min(9, pd.Length)..] : "";
        await using var dc = new SqlConnection(cs); await dc.OpenAsync();
        await using var dq = new SqlCommand(@"IF NOT EXISTS (SELECT 1 FROM dbo.Clients WHERE Id=@Id)
            SELECT TOP 1 Name FROM dbo.Clients WHERE Co=@co AND ((@n<>'' AND REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(Name,N' ',N''),N'أ',N'ا'),N'إ',N'ا'),N'آ',N'ا'),N'ة',N'ه'),N'ى',N'ي')=@n)
              OR (@p<>'' AND RIGHT(REPLACE(REPLACE(REPLACE(REPLACE(Phone,' ',''),'+',''),'-',''),'(',''),LEN(@p))=@p))", dc);
        dq.Parameters.AddWithValue("@Id", rid); dq.Parameters.AddWithValue("@co", co); dq.Parameters.AddWithValue("@n", nm); dq.Parameters.AddWithValue("@p", p9);
        if (await dq.ExecuteScalarAsync() is string dupName) return Results.Json(new { dup = dupName }, statusCode: 409);
    }
    var names = m.Cols.Select(x => x.Col).ToArray();
    var sql = $"UPDATE dbo.{m.Table} SET " + string.Concat(names.Select(n => $"{n}=@{n},")) +
              $"Data=@Data, Updated=SYSUTCDATETIME() WHERE Id=@Id AND Co=@co; " +
              $"IF @@ROWCOUNT=0 INSERT dbo.{m.Table}(Id,Co," + string.Concat(names.Select(n => n + ",")) +
              "Data,Updated) VALUES(@Id,@co," + string.Concat(names.Select(n => "@" + n + ",")) + "@Data,SYSUTCDATETIME());";
    await using var c = new SqlConnection(cs);
    await c.OpenAsync();
    await using var cmd = new SqlCommand(sql, c);
    cmd.Parameters.AddWithValue("@Id", rid); cmd.Parameters.AddWithValue("@co", co);
    var dataText = body.GetRawText();
    if (col == "settings")
    {
        // قواعد المناديب بتتحفظ من endpoint لوحدها؛ ما نمسحهاش لما الأدمن يحفظ الإعدادات
        await using var rq = new SqlCommand("SELECT JSON_QUERY(Data,'$.repRules') FROM dbo.Settings WHERE Co=@co", c);
        rq.Parameters.AddWithValue("@co", co);
        if (await rq.ExecuteScalarAsync() is string rr && rr != "")
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(dataText)!.AsObject();
            node["repRules"] = System.Text.Json.Nodes.JsonNode.Parse(rr); dataText = node.ToJsonString();
        }
    }
    cmd.Parameters.AddWithValue("@Data", dataText);
    foreach (var x in m.Cols)
        cmd.Parameters.AddWithValue("@" + x.Col, x.IsDate ? (object?)Dt(body, x.Json) ?? DBNull.Value
                                                          : (object?)Str(body, x.Json, x.Len) ?? DBNull.Value);
    await cmd.ExecuteNonQueryAsync();
    return Results.NoContent();
});

// ===== بلاي بوك المبيعات 2027 (خطة الأسابيع + التسويق) — نسخة واحدة للشركة، للإدارة وقادة الفرق =====
// خطة لكل سنة: PlaybookY (Co, Y). خطة 2027 القديمة (جدول Playbook) بتتنقل له لوحدها
async Task EnsurePb(SqlConnection c) { await using var q = new SqlCommand(@"IF OBJECT_ID(N'dbo.PlaybookY') IS NULL CREATE TABLE dbo.PlaybookY(Co nvarchar(40) NOT NULL, Y int NOT NULL, Data nvarchar(max) NOT NULL, UpdatedBy nvarchar(200) NULL, Updated datetime2(0) NOT NULL DEFAULT SYSUTCDATETIME(), CONSTRAINT PK_PlaybookY PRIMARY KEY (Co, Y));
  IF OBJECT_ID(N'dbo.Playbook') IS NOT NULL INSERT dbo.PlaybookY(Co,Y,Data,UpdatedBy,Updated) SELECT p.Co,2027,p.Data,p.UpdatedBy,p.Updated FROM dbo.Playbook p WHERE NOT EXISTS(SELECT 1 FROM dbo.PlaybookY y WHERE y.Co=p.Co AND y.Y=2027);", c); await q.ExecuteNonQueryAsync(); }
static int PbYear(HttpContext ctx) => int.TryParse(ctx.Request.Query["y"], out var y) && y >= 2020 && y <= 2100 ? y : 2027;
app.MapGet("/api/playbook", async (HttpContext ctx) =>
{
    if (IsRep(ctx)) return Results.StatusCode(403);
    await using var c = new SqlConnection(cs); await c.OpenAsync(); await EnsurePb(c);
    await using var q = new SqlCommand("SELECT Data, ISNULL(UpdatedBy,''), Updated FROM dbo.PlaybookY WHERE Co=@co AND Y=@y", c); q.Parameters.AddWithValue("@co", Tn(ctx)); q.Parameters.AddWithValue("@y", PbYear(ctx));
    await using var r = await q.ExecuteReaderAsync();
    if (!await r.ReadAsync()) return Results.Json(new { data = (object?)null });
    return Results.Json(new { data = JsonDocument.Parse(r.GetString(0)).RootElement, by = r.GetString(1), at = DateTime.SpecifyKind(r.GetDateTime(2), DateTimeKind.Utc).ToString("o") });
});
app.MapPut("/api/playbook", async (HttpContext ctx) =>
{
    if (IsRep(ctx)) return Results.StatusCode(403);
    using var sr = new StreamReader(ctx.Request.Body); var txt = await sr.ReadToEndAsync();
    if (txt.Length > 2_000_000) return Results.StatusCode(413);
    try { using var d = JsonDocument.Parse(txt); if (d.RootElement.ValueKind != JsonValueKind.Object) return Results.BadRequest(); } catch { return Results.BadRequest(); }
    await using var c = new SqlConnection(cs); await c.OpenAsync(); await EnsurePb(c);
    var create = ctx.Request.Query["create"] == "1";
    await using var q = new SqlCommand(create
        ? "IF EXISTS(SELECT 1 FROM dbo.PlaybookY WHERE Co=@co AND Y=@y) SELECT -1 ELSE BEGIN INSERT dbo.PlaybookY(Co,Y,Data,UpdatedBy) VALUES(@co,@y,@d,@b); SELECT 1 END"
        : "UPDATE dbo.PlaybookY SET Data=@d,UpdatedBy=@b,Updated=SYSUTCDATETIME() WHERE Co=@co AND Y=@y; IF @@ROWCOUNT=0 INSERT dbo.PlaybookY(Co,Y,Data,UpdatedBy) VALUES(@co,@y,@d,@b); SELECT 1", c);
    q.Parameters.AddWithValue("@co", Tn(ctx)); q.Parameters.AddWithValue("@y", PbYear(ctx)); q.Parameters.AddWithValue("@d", txt); q.Parameters.AddWithValue("@b", (string?)ctx.Items["uid"] ?? "");
    if (Convert.ToInt32(await q.ExecuteScalarAsync()) < 0) return Results.Json(new { error = "فيه خطة للسنة دي أصلًا" }, statusCode: 409);
    return Results.NoContent();
});
app.MapGet("/api/playbook/years", async (HttpContext ctx) =>
{
    if (IsRep(ctx)) return Results.StatusCode(403);
    await using var c = new SqlConnection(cs); await c.OpenAsync(); await EnsurePb(c);
    await using var q = new SqlCommand("SELECT Y, Updated FROM dbo.PlaybookY WHERE Co=@co ORDER BY Y", c); q.Parameters.AddWithValue("@co", Tn(ctx));
    var l = new List<object>(); await using (var r = await q.ExecuteReaderAsync()) while (await r.ReadAsync()) l.Add(new { y = r.GetInt32(0), at = DateTime.SpecifyKind(r.GetDateTime(1), DateTimeKind.Utc).ToString("o") });
    return Results.Json(new { years = l });
});

// ===== مرفقات العميل (عقد، عرض سعر، …) =====
async Task<bool> CanClient(HttpContext ctx, SqlConnection c, string cid)
{
    if (!NotAdmin(ctx))
    {
        await using var a = new SqlCommand("SELECT COUNT(*) FROM dbo.Clients WHERE Id=@ri AND Co=@co", c);
        a.Parameters.AddWithValue("@ri", RowId(ctx, cid)); a.Parameters.AddWithValue("@co", Tn(ctx));
        return (int)(await a.ExecuteScalarAsync() ?? 0) > 0;
    }
    var ids = IsMgr(ctx) ? await TeamReps(c, (string?)ctx.Items["rep"] ?? "", Tn(ctx)) : new List<string> { (string?)ctx.Items["rep"] ?? "\u0001" };
    await using var q = new SqlCommand("", c); var lst = InList(ids, q);
    q.CommandText = "SELECT COUNT(*) FROM dbo.Clients WHERE Co=@co AND Id=@ri AND (JSON_VALUE(Data,'$.owner') IN " + lst +
        " OR JSON_VALUE(Data,'$.id') IN (SELECT JSON_VALUE(Data,'$.cid') FROM dbo.Visits WHERE Co=@co AND Rep IN " + lst + "))";
    q.Parameters.AddWithValue("@ri", RowId(ctx, cid)); q.Parameters.AddWithValue("@co", Tn(ctx));
    return (int)(await q.ExecuteScalarAsync() ?? 0) > 0;
}

app.MapGet("/api/clients/{cid}/files", async (HttpContext ctx, string cid) =>
{
    await using var c = new SqlConnection(cs); await c.OpenAsync();
    if (!await CanClient(ctx, c, cid)) return Results.StatusCode(403);
    await using var q = new SqlCommand("SELECT Id,Name,Kind,Size,Ctype,At,ByUser FROM dbo.Files WHERE ClientId=@c AND Co=@co ORDER BY At DESC", c);
    q.Parameters.AddWithValue("@c", cid); q.Parameters.AddWithValue("@co", Tn(ctx));
    await using var r = await q.ExecuteReaderAsync();
    var l = new List<object>();
    while (await r.ReadAsync()) l.Add(new { id = r.GetString(0), name = r.GetString(1), kind = r.IsDBNull(2) ? "" : r.GetString(2), size = r.GetInt32(3),
        type = r.IsDBNull(4) ? "" : r.GetString(4), at = r.GetDateTime(5).ToString("yyyy-MM-dd"), by = r.IsDBNull(6) ? "" : r.GetString(6) });
    return Results.Json(l);
});

app.MapPost("/api/clients/{cid}/files", async (HttpContext ctx, string cid, string name, string? kind) =>
{
    const int Max = 26 * 1024 * 1024;
    name = Path.GetFileName(name ?? "").Trim();
    if (name.Length is 0 or > 200 || cid.Length is 0 or > 100) return Results.BadRequest();
    if (ctx.Request.ContentLength > Max) return Results.StatusCode(413);
    using var ms = new MemoryStream();
    var buf = new byte[81920]; int n;
    while ((n = await ctx.Request.Body.ReadAsync(buf)) > 0) { ms.Write(buf, 0, n); if (ms.Length > Max) return Results.StatusCode(413); }
    if (ms.Length == 0) return Results.BadRequest();
    await using var c = new SqlConnection(cs); await c.OpenAsync();
    if (!await CanClient(ctx, c, cid)) return Results.StatusCode(403);
    var fid = Guid.NewGuid().ToString("N");
    await using var q = new SqlCommand("INSERT dbo.Files(Id,ClientId,Name,Kind,Ctype,Size,Data,ByUser,Co) VALUES(@i,@c,@n,@k,@t,@s,@d,@b,@co)", c);
    q.Parameters.AddWithValue("@co", Tn(ctx));
    q.Parameters.AddWithValue("@i", fid); q.Parameters.AddWithValue("@c", cid); q.Parameters.AddWithValue("@n", name);
    q.Parameters.AddWithValue("@k", (kind ?? "").Trim() is { Length: > 0 and <= 50 } k ? k : DBNull.Value);
    q.Parameters.AddWithValue("@t", ctx.Request.ContentType is { Length: > 0 and <= 120 } t ? t : "application/octet-stream");
    q.Parameters.AddWithValue("@s", (int)ms.Length); q.Parameters.Add("@d", System.Data.SqlDbType.VarBinary, -1).Value = ms.ToArray();
    q.Parameters.AddWithValue("@b", (string?)ctx.Items["uid"] ?? "");
    await q.ExecuteNonQueryAsync();
    return Results.Json(new { id = fid });
});

app.MapGet("/api/files/{fid}", async (HttpContext ctx, string fid) =>
{
    await using var c = new SqlConnection(cs); await c.OpenAsync();
    string cid, name, type; byte[] data;
    await using (var q = new SqlCommand("SELECT ClientId,Name,Ctype,Data FROM dbo.Files WHERE Id=@i AND Co=@co", c))
    {
        q.Parameters.AddWithValue("@i", fid); q.Parameters.AddWithValue("@co", Tn(ctx));
        await using var r = await q.ExecuteReaderAsync();
        if (!await r.ReadAsync()) return Results.NotFound();
        cid = r.GetString(0); name = r.GetString(1); type = r.IsDBNull(2) ? "application/octet-stream" : r.GetString(2); data = (byte[])r[3];
    }
    if (!await CanClient(ctx, c, cid)) return Results.StatusCode(403);
    return Results.File(data, type, name);
});

app.MapDelete("/api/files/{fid}", async (HttpContext ctx, string fid) =>
{
    await using var c = new SqlConnection(cs); await c.OpenAsync();
    await using var q = new SqlCommand("DELETE FROM dbo.Files WHERE Id=@i AND Co=@co AND (@a=1 OR ByUser=@u)", c);
    q.Parameters.AddWithValue("@co", Tn(ctx));
    q.Parameters.AddWithValue("@i", fid); q.Parameters.AddWithValue("@a", NotAdmin(ctx) ? 0 : 1); q.Parameters.AddWithValue("@u", (string?)ctx.Items["uid"] ?? "");
    return await q.ExecuteNonQueryAsync() > 0 ? Results.NoContent() : Results.StatusCode(403);
});

// ===== لوحة الشركات (للسوبر أدمن بس = أدمن متاجر الجودة) =====
app.MapGet("/api/me/company", async (HttpContext ctx) =>
{
    await using var c = new SqlConnection(cs); await c.OpenAsync();
    await using var q = new SqlCommand("SELECT Name FROM dbo.Companies WHERE Code=@c", c); q.Parameters.AddWithValue("@c", Tn(ctx));
    return Results.Json(new { code = Tn(ctx), name = (string?)await q.ExecuteScalarAsync() ?? "", super = IsSuper(ctx) });
});
app.MapGet("/api/super/companies", async (HttpContext ctx) =>
{
    if (!IsSuper(ctx)) return Results.StatusCode(403);
    await using var c = new SqlConnection(cs); await c.OpenAsync();
    await using var q = new SqlCommand(@"SELECT co.Code,co.Name,co.Active,co.Created,co.Notes,
        (SELECT COUNT(*) FROM dbo.Users u WHERE u.Co=co.Code),(SELECT COUNT(*) FROM dbo.Clients x WHERE x.Co=co.Code),(SELECT COUNT(*) FROM dbo.Visits v WHERE v.Co=co.Code),
        (SELECT TOP 1 Username FROM dbo.Users a WHERE a.Co=co.Code AND a.Role='admin') FROM dbo.Companies co ORDER BY co.Created", c);
    await using var r = await q.ExecuteReaderAsync();
    var l = new List<object>();
    while (await r.ReadAsync()) l.Add(new { code = r.GetString(0), name = r.GetString(1), active = r.GetBoolean(2), created = r.GetDateTime(3).ToString("yyyy-MM-dd"), notes = r.IsDBNull(4) ? "" : r.GetString(4),
        users = r.GetInt32(5), clients = r.GetInt32(6), visits = r.GetInt32(7), admin = r.IsDBNull(8) ? "" : r.GetString(8) });
    return Results.Json(l);
});
app.MapPut("/api/super/companies/{code}", async (HttpContext ctx, string code, JsonElement b) =>
{
    if (!IsSuper(ctx)) return Results.StatusCode(403);
    code = code.Trim().ToLowerInvariant();
    if (!System.Text.RegularExpressions.Regex.IsMatch(code, "^[a-z0-9][a-z0-9-]{1,38}$")) return Results.BadRequest(new { error = "code" });
    var name = (Str(b, "name", 200) ?? "").Trim(); if (name.Length < 2) return Results.BadRequest(new { error = "name" });
    var act = !(b.TryGetProperty("active", out var av) && av.ValueKind == JsonValueKind.False);
    if (code == "jawda" && !act) return Results.BadRequest(new { error = "self" });
    var au = (Str(b, "adminUser", 100) ?? "").Trim().ToLowerInvariant(); var ap = Str(b, "adminPass", 200) ?? "";
    if (ap.Length is > 0 and < 6) return Results.BadRequest(new { error = "pass" });
    await using var c = new SqlConnection(cs); await c.OpenAsync();
    await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
    await using (var q = new SqlCommand(@"IF EXISTS (SELECT 1 FROM dbo.Companies WHERE Code=@c) UPDATE dbo.Companies SET Name=@n, Active=@a, Notes=@o WHERE Code=@c
        ELSE INSERT dbo.Companies(Code,Name,Active,Notes) VALUES(@c,@n,@a,@o)", c, tx))
    {
        q.Parameters.AddWithValue("@c", code); q.Parameters.AddWithValue("@n", name); q.Parameters.AddWithValue("@a", act);
        q.Parameters.AddWithValue("@o", (object?)Str(b, "notes", 1000) ?? DBNull.Value);
        await q.ExecuteNonQueryAsync();
    }
    if (au.Length >= 3 && ap.Length >= 6 && code != "jawda")
    {
        try
        {
            await using var u = new SqlCommand(@"UPDATE dbo.Users SET Username=@u, Hash=@h, Active=1, Ver=Ver+1 WHERE Id=@i;
                IF @@ROWCOUNT=0 INSERT dbo.Users(Id,Username,Hash,Role,Active,Changed,Co) VALUES(@i,@u,@h,'admin',1,0,@c)", c, tx);
            u.Parameters.AddWithValue("@i", code + ":admin"); u.Parameters.AddWithValue("@u", au); u.Parameters.AddWithValue("@h", HashPw(ap)); u.Parameters.AddWithValue("@c", code);
            await u.ExecuteNonQueryAsync();
        }
        catch (SqlException ex) when (ex.Number is 2601 or 2627) { await tx.RollbackAsync(); return Results.Conflict(); }
    }
    await tx.CommitAsync();
    return Results.NoContent();
});

// حذف الزيارات المكررة في الداتابيز نفسها (أدمن): نفس المندوب + نفس اليوم + نفس اسم العميل → يفضل واحدة
app.MapPost("/api/dedupe", async (HttpContext ctx) =>
{
    if (NotAdmin(ctx)) return Results.StatusCode(403);
    await using var c = new SqlConnection(cs); await c.OpenAsync();
    await using var cmd = new SqlCommand(@"WITH x AS (SELECT Id, ROW_NUMBER() OVER (PARTITION BY Rep, VisitDate,
          REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(ISNULL(JSON_VALUE(Data,'$.name'),ClientId),N' ',N''),N'أ',N'ا'),N'إ',N'ا'),N'ة',N'ه'),N'ى',N'ي')
          ORDER BY CASE WHEN JSON_VALUE(Data,'$.src')='import' THEN 1 ELSE 0 END, Updated DESC) rn FROM dbo.Visits WHERE Co=@co)
        DELETE FROM x WHERE rn>1; SELECT @@ROWCOUNT;", c);
    cmd.Parameters.AddWithValue("@co", Tn(ctx));
    var n = Convert.ToInt32(await cmd.ExecuteScalarAsync() ?? 0);
    return Results.Json(new { removed = n });
});

// حذف
app.MapDelete("/api/{col}/{id}", async (HttpContext ctx, string col, string id) =>
{
    if (NotAdmin(ctx) || !map.TryGetValue(col, out var m)) return Results.BadRequest();
    await using var c = new SqlConnection(cs);
    await c.OpenAsync();
    await using var cmd = new SqlCommand($"DELETE FROM dbo.{m.Table} WHERE Id=@Id AND Co=@co", c);
    cmd.Parameters.AddWithValue("@Id", RowId(ctx, id)); cmd.Parameters.AddWithValue("@co", Tn(ctx));
    await cmd.ExecuteNonQueryAsync();
    return Results.NoContent();
});

app.UseDefaultFiles();
app.UseStaticFiles();
// ===== قواعد التصنيف الخاصة بالمندوب/القائد: بتتخزن في الإعدادات تحت repRules.<repId> =====
app.MapPut("/api/rules/mine", async (HttpContext ctx) =>
{
    var key = (string?)ctx.Items["rep"] ?? "";
    if (key == "" || !System.Text.RegularExpressions.Regex.IsMatch(key, @"^[\w\-]{1,80}$")) return Results.StatusCode(403);
    var j = await JsonSerializer.DeserializeAsync<JsonElement>(ctx.Request.Body);
    if (!j.TryGetProperty("rules", out var rl) || rl.ValueKind != JsonValueKind.Array || rl.GetArrayLength() > 50) return Results.BadRequest();
    var raw = rl.GetRawText(); if (raw.Length > 20000) return Results.BadRequest();
    await using var c = new SqlConnection(cs); await c.OpenAsync();
    await using var q = new SqlCommand(@"UPDATE dbo.Settings SET Data=JSON_MODIFY(CASE WHEN JSON_QUERY(Data,'$.repRules') IS NULL THEN JSON_MODIFY(Data,'$.repRules',JSON_QUERY('{}')) ELSE Data END,'$.repRules.""'+@k+'""',JSON_QUERY(@j)), Updated=SYSUTCDATETIME() WHERE Co=@co", c);
    q.Parameters.AddWithValue("@k", key); q.Parameters.AddWithValue("@j", raw); q.Parameters.AddWithValue("@co", Tn(ctx));
    await q.ExecuteNonQueryAsync();
    return Results.NoContent();
});

// ===== البريد: كل يوزر بيربط إيميله (IMAP للقراءة + SMTP للإرسال). كلمة سر الإيميل بتتخزن مشفرة =====
var mailKey = SHA256.HashData(Encoding.UTF8.GetBytes(cs + accessCode + "fv-mail"));
string Enc(string s) { var n = RandomNumberGenerator.GetBytes(12); var p = Encoding.UTF8.GetBytes(s); var ct = new byte[p.Length]; var tag = new byte[16]; using var g = new AesGcm(mailKey, 16); g.Encrypt(n, p, ct, tag); return Convert.ToBase64String(n.Concat(tag).Concat(ct).ToArray()); }
string Dec(string s) { var b = Convert.FromBase64String(s); var p = new byte[b.Length - 28]; using var g = new AesGcm(mailKey, 16); g.Decrypt(b[..12], b[28..], b[12..28], p); return Encoding.UTF8.GetString(p); }
var gHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
var gTok = new System.Collections.Concurrent.ConcurrentDictionary<string, (string tok, DateTime exp)>();
var mailReady = false;
async Task EnsureMail(SqlConnection c)
{
    if (mailReady) return;
    await using var q = new SqlCommand(@"IF OBJECT_ID(N'dbo.MailAccounts') IS NULL
CREATE TABLE dbo.MailAccounts(UserId nvarchar(100) NOT NULL PRIMARY KEY, Co nvarchar(40) NOT NULL, Email nvarchar(200) NOT NULL, Name nvarchar(200) NULL,
  ImapHost nvarchar(200) NOT NULL, ImapPort int NOT NULL, SmtpHost nvarchar(200) NOT NULL, SmtpPort int NOT NULL, Login nvarchar(200) NOT NULL,
  Pass nvarchar(max) NOT NULL, Sig nvarchar(2000) NULL, Updated datetime2(0) NOT NULL DEFAULT SYSUTCDATETIME());", c);
    await q.ExecuteNonQueryAsync();
    await using var q2 = new SqlCommand("IF COL_LENGTH('dbo.MailAccounts','SigImg') IS NULL ALTER TABLE dbo.MailAccounts ADD SigImg varbinary(max) NULL, SigType nvarchar(40) NULL;", c);
    await q2.ExecuteNonQueryAsync();
    // أكتر من إيميل لكل يوزر: جدول MailBoxes (Id لكل حساب). الحسابات القديمة بتتنقل له مرة واحدة بكل بياناتها
    await using var q3 = new SqlCommand(@"IF OBJECT_ID(N'dbo.MailBoxes') IS NULL
CREATE TABLE dbo.MailBoxes(Id int IDENTITY(1,1) NOT NULL PRIMARY KEY, UserId nvarchar(100) NOT NULL, Co nvarchar(40) NOT NULL, Email nvarchar(200) NOT NULL, Name nvarchar(200) NULL,
  ImapHost nvarchar(200) NOT NULL, ImapPort int NOT NULL, SmtpHost nvarchar(200) NOT NULL, SmtpPort int NOT NULL, Login nvarchar(200) NOT NULL,
  Pass nvarchar(max) NOT NULL, Sig nvarchar(2000) NULL, SigImg varbinary(max) NULL, SigType nvarchar(40) NULL, Updated datetime2(0) NOT NULL DEFAULT SYSUTCDATETIME(), INDEX IX_MailBoxes_U (UserId, Co));
BEGIN TRAN;
INSERT INTO dbo.MailBoxes(UserId,Co,Email,Name,ImapHost,ImapPort,SmtpHost,SmtpPort,Login,Pass,Sig,SigImg,SigType)
  SELECT a.UserId,a.Co,a.Email,a.Name,a.ImapHost,a.ImapPort,a.SmtpHost,a.SmtpPort,a.Login,a.Pass,a.Sig,a.SigImg,a.SigType FROM dbo.MailAccounts a WITH (UPDLOCK)
  WHERE NOT EXISTS(SELECT 1 FROM dbo.MailBoxes b WHERE b.UserId=a.UserId AND b.Co=a.Co AND b.Email=a.Email);
DELETE a FROM dbo.MailAccounts a WHERE EXISTS(SELECT 1 FROM dbo.MailBoxes b WHERE b.UserId=a.UserId AND b.Co=a.Co AND b.Email=a.Email);
COMMIT;", c);
    await q3.ExecuteNonQueryAsync(); mailReady = true;
}
static int AccId(HttpContext ctx) => int.TryParse(ctx.Request.Query["acc"], out var n) && n > 0 ? n : 0;
// الحساب المطلوب (acc) أو أول حساب لليوزر
const string OAuthMark = "\u0001oauth2:";
const string AccPick = " FROM dbo.MailBoxes WHERE UserId=@u AND Co=@co AND (@id=0 OR Id=@id) ORDER BY Id";
async Task<(byte[]? data, string type)> GetSigImg(HttpContext ctx)
{
    await using var c = new SqlConnection(cs); await c.OpenAsync(); await EnsureMail(c);
    await using var q = new SqlCommand("SELECT TOP 1 SigImg,ISNULL(SigType,'image/png')" + AccPick, c);
    q.Parameters.AddWithValue("@u", (string?)ctx.Items["uid"] ?? ""); q.Parameters.AddWithValue("@co", Tn(ctx)); q.Parameters.AddWithValue("@id", AccId(ctx));
    await using var r = await q.ExecuteReaderAsync();
    if (!await r.ReadAsync() || r.IsDBNull(0)) return (null, "");
    return ((byte[])r[0], r.GetString(1));
}
async Task<MailAcc?> GetAcc(HttpContext ctx)
{
    await using var c = new SqlConnection(cs); await c.OpenAsync(); await EnsureMail(c);
    await using var q = new SqlCommand("SELECT TOP 1 Email,ISNULL(Name,''),ImapHost,ImapPort,SmtpHost,SmtpPort,Login,Pass,ISNULL(Sig,''),Id" + AccPick, c);
    q.Parameters.AddWithValue("@u", (string?)ctx.Items["uid"] ?? ""); q.Parameters.AddWithValue("@co", Tn(ctx)); q.Parameters.AddWithValue("@id", AccId(ctx));
    await using var r = await q.ExecuteReaderAsync();
    if (!await r.ReadAsync()) return null;
    ctx.Items["accId"] = r.GetInt32(9);
    string pass; try { pass = Dec(r.GetString(7)); } catch { pass = ""; }
    if (pass.StartsWith("grt:")) { var at = await GAccess(pass[4..]); pass = at == null ? "" : OAuthMark + at; }
    return new MailAcc(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt32(3), r.GetString(4), r.GetInt32(5), r.GetString(6), pass, r.GetString(8));
}
static async Task<MailKit.Net.Imap.ImapClient> Imap(MailAcc a, CancellationToken ct)
{
    var im = new MailKit.Net.Imap.ImapClient { Timeout = 25000 };
    await im.ConnectAsync(a.ImapHost, a.ImapPort, a.ImapPort == 993 ? MailKit.Security.SecureSocketOptions.SslOnConnect : MailKit.Security.SecureSocketOptions.StartTlsWhenAvailable, ct);
    if (a.Pass.StartsWith(OAuthMark)) await im.AuthenticateAsync(new MailKit.Security.SaslMechanismOAuth2(a.Login, a.Pass[OAuthMark.Length..]), ct);
    else await im.AuthenticateAsync(a.Login, a.Pass, ct);
    return im;
}
static async Task<MailKit.IMailFolder> Folder(MailKit.Net.Imap.ImapClient im, string? f, CancellationToken ct)
{
    // باقي الفولدرات: المسودات / المحذوفات / السبام / الأرشيف / المميزة بنجمة
    var spec = new Dictionary<string, (MailKit.SpecialFolder sf, MailKit.FolderAttributes at, string[] names)>
    {
        ["drafts"] = (MailKit.SpecialFolder.Drafts, MailKit.FolderAttributes.Drafts, new[] { "drafts", "draft", "inbox.drafts", "[gmail]/drafts", "المسودات" }),
        ["trash"] = (MailKit.SpecialFolder.Trash, MailKit.FolderAttributes.Trash, new[] { "trash", "deleted items", "deleted messages", "inbox.trash", "[gmail]/trash", "[gmail]/bin", "المحذوفات" }),
        ["junk"] = (MailKit.SpecialFolder.Junk, MailKit.FolderAttributes.Junk, new[] { "junk", "spam", "junk e-mail", "inbox.spam", "inbox.junk", "[gmail]/spam" }),
        ["archive"] = (MailKit.SpecialFolder.Archive, MailKit.FolderAttributes.Archive, new[] { "archive", "archives", "inbox.archive", "[gmail]/all mail" }),
        ["flagged"] = (MailKit.SpecialFolder.Flagged, MailKit.FolderAttributes.Flagged, new[] { "[gmail]/starred", "flagged", "starred" }),
    };
    if (f != null && spec.TryGetValue(f, out var sp))
    {
        try { var x = im.GetFolder(sp.sf); if (x != null) return x; } catch { }
        var ns0 = im.PersonalNamespaces.Count > 0 ? im.PersonalNamespaces[0] : null;
        if (ns0 != null)
            foreach (var x in await im.GetFoldersAsync(ns0, false, ct))
                if (x.Attributes.HasFlag(sp.at) || sp.names.Contains(x.FullName.ToLowerInvariant()) || sp.names.Contains(x.Name.ToLowerInvariant())) return x;
        if (f == "flagged") return im.Inbox;
        throw new InvalidOperationException("nofolder");
    }
    if (f == "sent")
    {
        try { var s = im.GetFolder(MailKit.SpecialFolder.Sent); if (s != null) return s; } catch { }
        var ns = im.PersonalNamespaces.Count > 0 ? im.PersonalNamespaces[0] : null;
        if (ns != null)
            foreach (var x in await im.GetFoldersAsync(ns, false, ct))
                if (x.Attributes.HasFlag(MailKit.FolderAttributes.Sent) || new[] { "sent", "sent items", "sent mail", "inbox.sent", "[gmail]/sent mail" }.Contains(x.FullName.ToLowerInvariant()) || x.Name.Equals("Sent", StringComparison.OrdinalIgnoreCase)) return x;
        throw new InvalidOperationException("nosent");
    }
    return im.Inbox;
}
static string MailErr(Exception ex) => ex switch
{
    MailKit.Security.AuthenticationException => "الإيميل أو كلمة السر غلط. لو Gmail لازم «كلمة مرور التطبيقات» (App Password) مش كلمة السر العادية.",
    System.Net.Sockets.SocketException or MailKit.Net.Imap.ImapProtocolException or MailKit.Net.Smtp.SmtpProtocolException or OperationCanceledException or TimeoutException => "مش قادر أوصل لسيرفر البريد. اتأكد من اسم السيرفر والبورت.",
    MailKit.Security.SslHandshakeException => "مشكلة في شهادة SSL لسيرفر البريد. جرّب بورت تاني.",
    MailKit.Net.Smtp.SmtpCommandException s => "السيرفر رفض الإرسال: " + s.Message,
    _ => "خطأ في البريد: " + ex.Message
};
IResult MailFail(Exception ex) => Results.Json(new { error = MailErr(ex) }, statusCode: 502);
static string Addr(InternetAddressList l) => string.Join(", ", l.Mailboxes.Select(m => string.IsNullOrWhiteSpace(m.Name) ? m.Address : m.Name + " <" + m.Address + ">"));

// ===== لينك مؤقت لمدير الفريق (بدون يوزر) يكتب "آخر متابعة" لعملاء متابعة الإدارة فقط =====
bool shareReady = false;
async Task EnsureShare(SqlConnection c)
{
    if (shareReady) return;
    await using var q = new SqlCommand(@"IF OBJECT_ID(N'dbo.ShareLinks') IS NULL CREATE TABLE dbo.ShareLinks(
        TokenHash nvarchar(64) NOT NULL PRIMARY KEY, Co nvarchar(50) NOT NULL, Kind nvarchar(20) NOT NULL, Payload nvarchar(max) NOT NULL,
        CreatedBy nvarchar(100) NULL, Created datetime2(3) NOT NULL DEFAULT SYSUTCDATETIME(), Expires datetime2(3) NOT NULL);", c);
    await q.ExecuteNonQueryAsync(); shareReady = true;
}
app.MapPost("/api/share/leader", async (HttpContext ctx) =>
{
    if (IsRep(ctx)) return Results.StatusCode(403);
    if (Limited(ctx, "shc" + ((string?)ctx.Items["uid"] ?? ""), 30)) return Results.StatusCode(429);
    var j = await JsonSerializer.DeserializeAsync<JsonElement>(ctx.Request.Body);
    if (!j.TryGetProperty("items", out var it) || it.ValueKind != JsonValueKind.Array || it.GetArrayLength() is 0 or > 400) return Results.BadRequest();
    var hours = j.TryGetProperty("hours", out var h) && h.TryGetInt32(out var hv) ? Math.Clamp(hv, 1, 72) : 24;
    var payload = JsonSerializer.Serialize(new { title = j.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "", items = it });
    if (payload.Length > 600_000) return Results.StatusCode(413);
    var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    var exp = DateTime.UtcNow.AddHours(hours);
    await using var c = new SqlConnection(cs); await c.OpenAsync(); await EnsureShare(c);
    await using var q = new SqlCommand("DELETE dbo.ShareLinks WHERE Expires<DATEADD(day,-7,SYSUTCDATETIME()); INSERT dbo.ShareLinks(TokenHash,Co,Kind,Payload,CreatedBy,Expires) VALUES(@h,@co,'leader',@p,@u,@e)", c);
    q.Parameters.AddWithValue("@h", Sha256Hex(token)); q.Parameters.AddWithValue("@co", Tn(ctx)); q.Parameters.AddWithValue("@p", payload);
    q.Parameters.AddWithValue("@u", (string?)ctx.Items["uid"] ?? ""); q.Parameters.AddWithValue("@e", exp);
    await q.ExecuteNonQueryAsync();
    return Results.Json(new { token, expires = new DateTimeOffset(exp, TimeSpan.Zero).ToUnixTimeMilliseconds() });
});
async Task<(string co, JsonElement items, string title, DateTime exp)?> PubLink(SqlConnection c, string token)
{
    if (token.Length is < 20 or > 64) return null;
    await EnsureShare(c);
    await using var q = new SqlCommand("SELECT Co,Payload,Expires FROM dbo.ShareLinks WHERE TokenHash=@h AND Kind='leader' AND Expires>SYSUTCDATETIME()", c);
    q.Parameters.AddWithValue("@h", Sha256Hex(token));
    await using var r = await q.ExecuteReaderAsync();
    if (!await r.ReadAsync()) return null;
    var p = JsonSerializer.Deserialize<JsonElement>(r.GetString(1));
    return (r.GetString(0), p.GetProperty("items"), p.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "", r.GetDateTime(2));
}
static string RowIdCo(string co, string id) => co == "jawda" ? id : co + ":" + id;
app.MapGet("/api/pub/{token}", async (HttpContext ctx, string token) =>
{
    if (Limited(ctx, "pubg", 120)) return Results.StatusCode(429);
    await using var c = new SqlConnection(cs); await c.OpenAsync();
    var L = await PubLink(c, token);
    if (L == null) return Results.Json(new { error = "اللينك انتهت صلاحيته أو مش صحيح — اطلب لينك جديد من الإدارة" }, statusCode: 410);
    var (co, items, title, exp) = L.Value;
    var ids = items.EnumerateArray().Select(x => x.TryGetProperty("id", out var i) ? i.GetString() ?? "" : "").Where(x => x != "").ToList();
    var notes = new Dictionary<string, object>();
    if (ids.Count > 0)
    {
        var prm = string.Join(",", ids.Select((_, i) => "@i" + i));
        await using var q = new SqlCommand($"SELECT Id,JSON_VALUE(Data,'$.leadNote'),JSON_VALUE(Data,'$.leadAt'),JSON_VALUE(Data,'$.leadBy') FROM dbo.Clients WHERE Co=@co AND Id IN ({prm})", c);
        q.Parameters.AddWithValue("@co", co); for (var i = 0; i < ids.Count; i++) q.Parameters.AddWithValue("@i" + i, RowIdCo(co, ids[i]));
        await using var r = await q.ExecuteReaderAsync();
        var pre = co == "jawda" ? "" : co + ":";
        while (await r.ReadAsync()) { var id = r.GetString(0); if (pre != "" && id.StartsWith(pre)) id = id[pre.Length..]; notes[id] = new { note = r.IsDBNull(1) ? "" : r.GetString(1), at = r.IsDBNull(2) ? "" : r.GetString(2), by = r.IsDBNull(3) ? "" : r.GetString(3) }; }
    }
    return Results.Json(new { title, expires = new DateTimeOffset(exp, TimeSpan.Zero).ToUnixTimeMilliseconds(), items, notes });
});
app.MapPost("/api/pub/{token}/note", async (HttpContext ctx, string token) =>
{
    if (Limited(ctx, "pubn", 200)) return Results.StatusCode(429);
    var j = await JsonSerializer.DeserializeAsync<JsonElement>(ctx.Request.Body);
    string S2(string k, int max) => j.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "").Trim() is var x && x.Length > max ? x[..max] : (v.GetString() ?? "").Trim() : "";
    var cid = S2("cid", 100); var note = S2("note", 1500); var by = S2("by", 80);
    if (cid == "") return Results.BadRequest();
    await using var c = new SqlConnection(cs); await c.OpenAsync();
    var L = await PubLink(c, token);
    if (L == null) return Results.Json(new { error = "اللينك انتهت صلاحيته — اطلب لينك جديد من الإدارة" }, statusCode: 410);
    var (co, items, _, _) = L.Value;
    if (!items.EnumerateArray().Any(x => x.TryGetProperty("id", out var i) && i.GetString() == cid)) return Results.StatusCode(403);
    var rid = RowIdCo(co, cid);
    await using var tx = (SqlTransaction)await c.BeginTransactionAsync();
    await using var rq = new SqlCommand("SELECT Data FROM dbo.Clients WITH (UPDLOCK) WHERE Id=@i AND Co=@co", c, tx);
    rq.Parameters.AddWithValue("@i", rid); rq.Parameters.AddWithValue("@co", co);
    if (await rq.ExecuteScalarAsync() is not string data) { await tx.RollbackAsync(); return Results.NotFound(); }
    var node = System.Text.Json.Nodes.JsonNode.Parse(data) as System.Text.Json.Nodes.JsonObject;
    if (node == null) { await tx.RollbackAsync(); return Results.StatusCode(500); }
    var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    node["leadNote"] = note; node["leadAt"] = now; node["leadBy"] = by;
    var log = node["leadLog"] as System.Text.Json.Nodes.JsonArray ?? new System.Text.Json.Nodes.JsonArray();
    if (note != "") log.Add(new System.Text.Json.Nodes.JsonObject { ["at"] = now, ["by"] = by, ["note"] = note });
    while (log.Count > 50) log.RemoveAt(0);
    node["leadLog"] = log.DeepClone();
    await using var wq = new SqlCommand("UPDATE dbo.Clients SET Data=@d,Updated=SYSUTCDATETIME() WHERE Id=@i AND Co=@co", c, tx);
    wq.Parameters.AddWithValue("@d", node.ToJsonString()); wq.Parameters.AddWithValue("@i", rid); wq.Parameters.AddWithValue("@co", co);
    await wq.ExecuteNonQueryAsync(); await tx.CommitAsync();
    return Results.Json(new { ok = true, at = now });
});
app.MapGet("/api/mail/account", async (HttpContext ctx) =>
{
    var a = await GetAcc(ctx);
    if (a == null) return Results.Json(new { linked = false });
    var (si, _) = await GetSigImg(ctx);
    return Results.Json(new { linked = true, id = (int)ctx.Items["accId"]!, email = a.Email, name = a.Name, imapHost = a.ImapHost, imapPort = a.ImapPort, smtpHost = a.SmtpHost, smtpPort = a.SmtpPort, login = a.Login, sig = a.Sig, hasSigImg = si != null });
});
// ===== ربط Gmail بزرار «تسجيل الدخول بجوجل» (OAuth) بدل كلمة مرور التطبيقات =====
async Task<(string id, string secret)> GCfg()
{
    var id = (builder.Configuration["Google:ClientId"] ?? "").Trim(); var sec = (builder.Configuration["Google:ClientSecret"] ?? "").Trim();
    if (id != "" && sec != "") return (id, sec);
    try
    {
        await using var c = new SqlConnection(cs); await c.OpenAsync();
        await using var q = new SqlCommand("IF OBJECT_ID(N'dbo.AppKV') IS NULL CREATE TABLE dbo.AppKV(K nvarchar(100) NOT NULL PRIMARY KEY, V nvarchar(max) NULL); SELECT K,V FROM dbo.AppKV WHERE K IN ('g.id','g.sec')", c);
        await using var r = await q.ExecuteReaderAsync();
        while (await r.ReadAsync()) { var v = r.IsDBNull(1) ? "" : r.GetString(1); if (r.GetString(0) == "g.id") id = v; else { try { sec = Dec(v); } catch { sec = ""; } } }
    }
    catch { }
    return (id, sec);
}
string GRedirect(HttpContext ctx) => (builder.Configuration["Google:Redirect"] ?? "").Trim() is { Length: > 0 } r ? r : "https://" + ctx.Request.Host + "/api/mail/google/cb";
async Task<string?> GAccess(string refresh)
{
    if (gTok.TryGetValue(refresh, out var t) && t.exp > DateTime.UtcNow.AddMinutes(2)) return t.tok;
    var (id, sec) = await GCfg(); if (id == "") return null;
    try
    {
        var res = await gHttp.PostAsync("https://oauth2.googleapis.com/token", new FormUrlEncodedContent(new Dictionary<string, string> { ["client_id"] = id, ["client_secret"] = sec, ["refresh_token"] = refresh, ["grant_type"] = "refresh_token" }));
        var j = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
        if (!res.IsSuccessStatusCode || !j.TryGetProperty("access_token", out var at)) { app.Logger.LogWarning("google refresh failed {s}", j.ToString()); return null; }
        var tok = at.GetString()!; gTok[refresh] = (tok, DateTime.UtcNow.AddSeconds(j.TryGetProperty("expires_in", out var e) ? e.GetInt32() : 3000));
        return tok;
    }
    catch (Exception ex) { app.Logger.LogWarning(ex, "google refresh"); return null; }
}
app.MapGet("/api/mail/google/config", async (HttpContext ctx) => { var (id, sec) = await GCfg(); return Results.Json(new { ready = id != "" && sec != "", canEdit = IsSuper(ctx), redirect = GRedirect(ctx) }); });
app.MapPut("/api/mail/google/config", async (HttpContext ctx) =>
{
    if (!IsSuper(ctx)) return Results.StatusCode(403);
    var j = await JsonSerializer.DeserializeAsync<JsonElement>(ctx.Request.Body);
    string S(string k) => j.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";
    var id = S("clientId"); var sec = S("clientSecret");
    if (!id.EndsWith(".apps.googleusercontent.com") || sec.Length < 10) return Results.Json(new { error = "الـ Client ID لازم يخلص بـ .apps.googleusercontent.com، واكتب الـ Client Secret" }, statusCode: 400);
    await using var c = new SqlConnection(cs); await c.OpenAsync();
    await using var q = new SqlCommand(@"IF OBJECT_ID(N'dbo.AppKV') IS NULL CREATE TABLE dbo.AppKV(K nvarchar(100) NOT NULL PRIMARY KEY, V nvarchar(max) NULL);
      MERGE dbo.AppKV t USING (VALUES('g.id',@i),('g.sec',@s)) v(K,V) ON t.K=v.K WHEN MATCHED THEN UPDATE SET V=v.V WHEN NOT MATCHED THEN INSERT(K,V) VALUES(v.K,v.V);", c);
    q.Parameters.AddWithValue("@i", id); q.Parameters.AddWithValue("@s", Enc(sec)); await q.ExecuteNonQueryAsync();
    return Results.Json(new { ok = true });
});
app.MapGet("/api/mail/google/start", async (HttpContext ctx) =>
{
    var (id, _) = await GCfg(); if (id == "") return Results.Json(new { error = "ربط جوجل لسه ما اتفعّلش — الأدمن يحط بيانات Google من إعدادات البريد" }, statusCode: 400);
    var pl = (string?)ctx.Items["uid"] + "|" + Tn(ctx) + "|" + DateTimeOffset.UtcNow.AddMinutes(15).ToUnixTimeSeconds() + "|" + Convert.ToHexString(RandomNumberGenerator.GetBytes(6));
    var st = Convert.ToBase64String(Encoding.UTF8.GetBytes(pl)).TrimEnd('=').Replace('+', '-').Replace('/', '_') + "." + Sign("g|" + pl);
    var url = "https://accounts.google.com/o/oauth2/v2/auth?" + string.Join("&", new Dictionary<string, string> { ["client_id"] = id, ["redirect_uri"] = GRedirect(ctx), ["response_type"] = "code", ["scope"] = "https://mail.google.com/ openid email profile", ["access_type"] = "offline", ["prompt"] = "consent select_account", ["state"] = st }.Select(kv => kv.Key + "=" + Uri.EscapeDataString(kv.Value)));
    return Results.Json(new { url });
});
app.MapGet("/api/mail/google/cb", async (HttpContext ctx, string? code, string? state, string? error) =>
{
    IResult Page(bool ok, string t) => Results.Content("<!doctype html><html dir='rtl' lang='ar'><meta charset='utf-8'><meta name='viewport' content='width=device-width,initial-scale=1'><title>ربط Gmail</title><body style='font-family:Tahoma,Arial;text-align:center;padding:48px 20px;background:#f3f7f8'><div style='max-width:420px;margin:auto;background:#fff;border-radius:16px;padding:28px;box-shadow:0 6px 24px #0001'><div style='font-size:48px'>" + (ok ? "✅" : "⚠️") + "</div><h2 style='color:#0A5C5E'>" + System.Net.WebUtility.HtmlEncode(t) + "</h2><p style='color:#555'>" + (ok ? "ارجع للتطبيق وافتح البريد — هتلاقي الإيميل في القايمة." : "ارجع للتطبيق وجرّب تاني.") + "</p><a href='/#mail' style='display:inline-block;margin-top:10px;background:#0A5C5E;color:#fff;padding:12px 22px;border-radius:12px;text-decoration:none'>فتح البريد</a></div><script>try{localStorage.setItem('fv-gok',Date.now())}catch(e){}" + (ok ? "setTimeout(function(){location.href='/#mail'},2500)" : "") + "</script></body></html>", "text/html; charset=utf-8");
    if (!string.IsNullOrEmpty(error)) return Page(false, "اتلغى الربط مع جوجل");
    var parts = (state ?? "").Split('.'); if (parts.Length != 2) return Page(false, "رابط الربط مش صالح");
    string pl; try { pl = Un64(parts[0]); } catch { return Page(false, "رابط الربط مش صالح"); }
    if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(Sign("g|" + pl)), Encoding.UTF8.GetBytes(parts[1]))) return Page(false, "رابط الربط مش صالح");
    var f = pl.Split('|'); if (f.Length != 4 || !long.TryParse(f[2], out var exp) || exp < DateTimeOffset.UtcNow.ToUnixTimeSeconds()) return Page(false, "رابط الربط انتهى — جرّب تاني");
    var (id, sec) = await GCfg(); if (id == "" || string.IsNullOrEmpty(code)) return Page(false, "ربط جوجل مش متفعّل");
    string refresh, access, email, name;
    try
    {
        var res = await gHttp.PostAsync("https://oauth2.googleapis.com/token", new FormUrlEncodedContent(new Dictionary<string, string> { ["code"] = code, ["client_id"] = id, ["client_secret"] = sec, ["redirect_uri"] = GRedirect(ctx), ["grant_type"] = "authorization_code" }));
        var j = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
        if (!res.IsSuccessStatusCode) { app.Logger.LogWarning("google code exchange {s}", j.ToString()); return Page(false, "جوجل رفض الربط"); }
        access = j.GetProperty("access_token").GetString()!; refresh = j.TryGetProperty("refresh_token", out var rt) ? rt.GetString() ?? "" : "";
        if (refresh == "") return Page(false, "جوجل ما ادّاش صلاحية دائمة — جرّب تاني");
        using var rq = new HttpRequestMessage(HttpMethod.Get, "https://openidconnect.googleapis.com/v1/userinfo"); rq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", access);
        var ui = JsonDocument.Parse(await (await gHttp.SendAsync(rq)).Content.ReadAsStringAsync()).RootElement;
        email = ui.GetProperty("email").GetString()!; name = ui.TryGetProperty("name", out var nm) ? nm.GetString() ?? "" : "";
    }
    catch (Exception ex) { app.Logger.LogWarning(ex, "google cb"); return Page(false, "حصلت مشكلة في الاتصال بجوجل"); }
    gTok["grt:" + refresh] = (access, DateTime.UtcNow.AddMinutes(50));
    await using var c = new SqlConnection(cs); await c.OpenAsync(); await EnsureMail(c);
    await using var q = new SqlCommand(@"DECLARE @t int; SELECT TOP 1 @t=Id FROM dbo.MailBoxes WHERE UserId=@u AND Co=@co AND Email=@e;
      IF @t IS NOT NULL UPDATE dbo.MailBoxes SET Pass=@p,ImapHost='imap.gmail.com',ImapPort=993,SmtpHost='smtp.gmail.com',SmtpPort=465,Login=@e,Updated=SYSUTCDATETIME() WHERE Id=@t;
      ELSE IF (SELECT COUNT(*) FROM dbo.MailBoxes WHERE UserId=@u AND Co=@co)<10 INSERT INTO dbo.MailBoxes(UserId,Co,Email,Name,ImapHost,ImapPort,SmtpHost,SmtpPort,Login,Pass,Sig) VALUES(@u,@co,@e,@n,'imap.gmail.com',993,'smtp.gmail.com',465,@e,@p,'');", c);
    q.Parameters.AddWithValue("@u", f[0]); q.Parameters.AddWithValue("@co", f[1]); q.Parameters.AddWithValue("@e", email); q.Parameters.AddWithValue("@n", name); q.Parameters.AddWithValue("@p", Enc("grt:" + refresh));
    await q.ExecuteNonQueryAsync();
    return Page(true, "اتربط " + email + " ✓");
});
app.MapGet("/api/mail/accounts", async (HttpContext ctx) =>
{
    await using var c = new SqlConnection(cs); await c.OpenAsync(); await EnsureMail(c);
    await using var q = new SqlCommand("SELECT Id,Email,ISNULL(Name,''),ImapHost,CASE WHEN SigImg IS NULL THEN 0 ELSE 1 END FROM dbo.MailBoxes WHERE UserId=@u AND Co=@co ORDER BY Id", c);
    q.Parameters.AddWithValue("@u", (string?)ctx.Items["uid"] ?? ""); q.Parameters.AddWithValue("@co", Tn(ctx));
    var l = new List<object>();
    await using (var r = await q.ExecuteReaderAsync())
        while (await r.ReadAsync()) l.Add(new { id = r.GetInt32(0), email = r.GetString(1), name = r.GetString(2), gmail = r.GetString(3).Contains("gmail", StringComparison.OrdinalIgnoreCase), hasSigImg = r.GetInt32(4) == 1 });
    return Results.Json(new { items = l });
});
app.MapGet("/api/mail/sigimg", async (HttpContext ctx) =>
{
    var (d, t) = await GetSigImg(ctx);
    return d == null ? Results.NotFound() : Results.File(d, t);
});
app.MapPut("/api/mail/sigimg", async (HttpContext ctx) =>
{
    if (Limited(ctx, "sg" + ((string?)ctx.Items["uid"] ?? ""), 20)) return Results.StatusCode(429);
    var j = await JsonSerializer.DeserializeAsync<JsonElement>(ctx.Request.Body);
    var b64 = j.TryGetProperty("data", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    byte[]? data = null; string type = "image/png";
    if (b64 != "")
    {
        try { data = Convert.FromBase64String(b64); } catch { return Results.Json(new { error = "الصورة مش مظبوطة" }, statusCode: 400); }
        if (data.Length > 1024 * 1024) return Results.Json(new { error = "صورة التوقيع أكبر من 1 ميجا — صغّرها" }, statusCode: 413);
        bool Is(params byte[] m) => data.Length > m.Length && m.Select((x, i) => data[i] == x).All(z => z);
        type = Is(0x89, 0x50, 0x4E, 0x47) ? "image/png" : Is(0xFF, 0xD8, 0xFF) ? "image/jpeg" : Is(0x47, 0x49, 0x46) ? "image/gif" : "";
        if (type == "") return Results.Json(new { error = "ارفع صورة PNG أو JPG" }, statusCode: 400);
    }
    await using var c = new SqlConnection(cs); await c.OpenAsync(); await EnsureMail(c);
    await using var q = new SqlCommand("UPDATE dbo.MailBoxes SET SigImg=@d,SigType=@t,Updated=SYSUTCDATETIME() WHERE Id=(SELECT TOP 1 Id" + AccPick + ")", c);
    q.Parameters.Add("@d", System.Data.SqlDbType.VarBinary, -1).Value = (object?)data ?? DBNull.Value;
    q.Parameters.AddWithValue("@t", type); q.Parameters.AddWithValue("@u", (string?)ctx.Items["uid"] ?? ""); q.Parameters.AddWithValue("@co", Tn(ctx)); q.Parameters.AddWithValue("@id", AccId(ctx));
    var n = await q.ExecuteNonQueryAsync();
    return n == 0 ? Results.Json(new { error = "اربط الإيميل الأول وبعدين ارفع التوقيع" }, statusCode: 400) : Results.Json(new { ok = true, hasSigImg = data != null });
});
app.MapPut("/api/mail/account", async (HttpContext ctx) =>
{
    if (Limited(ctx, "m" + ((string?)ctx.Items["uid"] ?? ""), 10)) return Results.StatusCode(429);
    var j = await JsonSerializer.DeserializeAsync<JsonElement>(ctx.Request.Body);
    string S(string k) => j.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";
    int N(string k, int d) => j.TryGetProperty(k, out var v) && v.TryGetInt32(out var n) && n > 0 && n < 65536 ? n : d;
    var id = j.TryGetProperty("id", out var iv) && iv.TryGetInt32(out var ii) && ii > 0 ? ii : 0;
    MailAcc? old = null;
    if (id > 0) { ctx.Request.QueryString = new QueryString("?acc=" + id); old = await GetAcc(ctx); if (old == null) return Results.Json(new { error = "الحساب ده مش موجود" }, statusCode: 404); }
    var pass = S("pass"); if (pass == "" && old != null) pass = old.Pass;
    var a = new MailAcc(S("email"), S("name"), S("imapHost"), N("imapPort", 993), S("smtpHost"), N("smtpPort", 465), S("login") == "" ? S("email") : S("login"), pass, S("sig"));
    if (!a.Email.Contains('@') || a.ImapHost == "" || a.SmtpHost == "" || pass == "") return Results.Json(new { error = "كمّل البيانات: الإيميل والسيرفرات وكلمة السر" }, statusCode: 400);
    try { using var cts = new CancellationTokenSource(30000); using var im = await Imap(a, cts.Token); await im.DisconnectAsync(true); }
    catch (Exception ex) { app.Logger.LogWarning(ex, "mail test failed"); return MailFail(ex); }
    await using var c = new SqlConnection(cs); await c.OpenAsync(); await EnsureMail(c);
    // تعديل حساب موجود (id) — أو لو نفس الإيميل متربط قبل كده نحدّثه — وإلا حساب جديد (لحد 10)
    await using var q = new SqlCommand(@"DECLARE @t int=@id;
      IF @t=0 SELECT TOP 1 @t=Id FROM dbo.MailBoxes WHERE UserId=@u AND Co=@co AND Email=@e;
      IF @t>0 BEGIN UPDATE dbo.MailBoxes SET Email=@e,Name=@n,ImapHost=@ih,ImapPort=@ip,SmtpHost=@sh,SmtpPort=@sp,Login=@l,Pass=@p,Sig=@g,Updated=SYSUTCDATETIME() WHERE Id=@t AND UserId=@u AND Co=@co; SELECT @t; END
      ELSE IF (SELECT COUNT(*) FROM dbo.MailBoxes WHERE UserId=@u AND Co=@co)>=10 SELECT -1;
      ELSE BEGIN INSERT INTO dbo.MailBoxes(UserId,Co,Email,Name,ImapHost,ImapPort,SmtpHost,SmtpPort,Login,Pass,Sig) VALUES(@u,@co,@e,@n,@ih,@ip,@sh,@sp,@l,@p,@g); SELECT CAST(SCOPE_IDENTITY() AS int); END", c);
    q.Parameters.AddWithValue("@u", (string?)ctx.Items["uid"] ?? ""); q.Parameters.AddWithValue("@co", Tn(ctx)); q.Parameters.AddWithValue("@id", id);
    q.Parameters.AddWithValue("@e", a.Email); q.Parameters.AddWithValue("@n", a.Name); q.Parameters.AddWithValue("@ih", a.ImapHost); q.Parameters.AddWithValue("@ip", a.ImapPort);
    q.Parameters.AddWithValue("@sh", a.SmtpHost); q.Parameters.AddWithValue("@sp", a.SmtpPort); q.Parameters.AddWithValue("@l", a.Login); q.Parameters.AddWithValue("@p", Enc(pass)); q.Parameters.AddWithValue("@g", a.Sig);
    var nid = Convert.ToInt32(await q.ExecuteScalarAsync());
    if (nid < 0) return Results.Json(new { error = "أقصى عدد 10 إيميلات لكل يوزر" }, statusCode: 400);
    return Results.Json(new { ok = true, id = nid });
});
app.MapDelete("/api/mail/account", async (HttpContext ctx) =>
{
    await using var c = new SqlConnection(cs); await c.OpenAsync(); await EnsureMail(c);
    await using var q = new SqlCommand("DELETE FROM dbo.MailBoxes WHERE UserId=@u AND Co=@co AND Id=(SELECT TOP 1 Id" + AccPick + ")", c); q.Parameters.AddWithValue("@u", (string?)ctx.Items["uid"] ?? ""); q.Parameters.AddWithValue("@co", Tn(ctx)); q.Parameters.AddWithValue("@id", AccId(ctx));
    await q.ExecuteNonQueryAsync(); return Results.NoContent();
});
app.MapGet("/api/mail/list", async (HttpContext ctx, string? folder, string? q, int? page) =>
{
    var a = await GetAcc(ctx); if (a == null) return Results.Json(new { error = "nolink" }, statusCode: 404);
    try
    {
        using var cts = new CancellationTokenSource(45000); var ct = cts.Token;
        using var im = await Imap(a, ct);
        var f = await Folder(im, folder, ct); await f.OpenAsync(MailKit.FolderAccess.ReadOnly, ct);
        IList<MailKit.UniqueId> uids;
        if (!string.IsNullOrWhiteSpace(q))
        {
            var t = q.Trim();
            uids = await f.SearchAsync(MailKit.Search.SearchQuery.SubjectContains(t).Or(MailKit.Search.SearchQuery.FromContains(t)).Or(MailKit.Search.SearchQuery.ToContains(t)), ct);
        }
        else uids = await f.SearchAsync(folder == "flagged" && f == im.Inbox ? MailKit.Search.SearchQuery.Flagged : MailKit.Search.SearchQuery.All, ct);
        var ps = 30; var pg = Math.Max(0, page ?? 0);
        var pick = uids.OrderByDescending(u => u.Id).Skip(pg * ps).Take(ps).ToList();
        var items = new List<object>();
        if (pick.Count > 0)
        {
            var sums = await f.FetchAsync(pick, new MailKit.FetchRequest(MailKit.MessageSummaryItems.UniqueId | MailKit.MessageSummaryItems.Envelope | MailKit.MessageSummaryItems.Flags | MailKit.MessageSummaryItems.BodyStructure | MailKit.MessageSummaryItems.InternalDate | MailKit.MessageSummaryItems.PreviewText), ct);
            foreach (var m in sums.OrderByDescending(x => x.UniqueId.Id))
            {
                var fr = m.Envelope.From.Mailboxes.FirstOrDefault();
                items.Add(new
                {
                    uid = m.UniqueId.Id,
                    from = fr == null ? "" : (string.IsNullOrWhiteSpace(fr.Name) ? fr.Address : fr.Name),
                    fromAddr = fr?.Address ?? "",
                    to = Addr(m.Envelope.To),
                    subject = m.Envelope.Subject ?? "",
                    date = (m.Envelope.Date ?? m.InternalDate)?.ToUniversalTime().ToString("o"),
                    seen = m.Flags?.HasFlag(MailKit.MessageFlags.Seen) ?? true,
                    flag = m.Flags?.HasFlag(MailKit.MessageFlags.Flagged) ?? false,
                    att = m.Attachments?.Any() ?? false,
                    atts = (m.Attachments ?? Enumerable.Empty<MailKit.BodyPartBasic>()).Take(6).Select((x, i) => new { i, name = x.FileName ?? x.ContentType?.Name ?? ("مرفق " + (i + 1)), size = (long)x.Octets, type = x.ContentType?.MimeType ?? "" }).ToList(),
                    preview = (m.PreviewText ?? "").Trim()
                });
            }
        }
        await im.DisconnectAsync(true, ct);
        return Results.Json(new { total = uids.Count, page = pg, items });
    }
    catch (Exception ex) { return MailFail(ex); }
});
app.MapGet("/api/mail/msg", async (HttpContext ctx, string? folder, uint uid) =>
{
    var a = await GetAcc(ctx); if (a == null) return Results.Json(new { error = "nolink" }, statusCode: 404);
    try
    {
        using var cts = new CancellationTokenSource(45000); var ct = cts.Token;
        using var im = await Imap(a, ct);
        var f = await Folder(im, folder, ct); await f.OpenAsync(MailKit.FolderAccess.ReadWrite, ct);
        var u = new MailKit.UniqueId(uid);
        var m = await f.GetMessageAsync(u, ct);
        try { await f.StoreAsync(u, new MailKit.StoreFlagsRequest(MailKit.StoreAction.Add, MailKit.MessageFlags.Seen) { Silent = true }, ct); } catch { }
        var atts = m.Attachments.Select((x, i) => new { i, name = x.ContentDisposition?.FileName ?? x.ContentType.Name ?? ("مرفق " + (i + 1)), type = x.ContentType.MimeType, size = x is MimeKit.MimePart mp0 && mp0.Content != null ? mp0.Content.Stream.Length : 0L }).ToList();
        await im.DisconnectAsync(true, ct);
        return Results.Json(new
        {
            uid, from = Addr(m.From), fromAddr = m.From.Mailboxes.FirstOrDefault()?.Address ?? "", to = Addr(m.To), cc = Addr(m.Cc),
            subject = m.Subject ?? "", date = m.Date.ToUniversalTime().ToString("o"), html = m.HtmlBody, text = m.TextBody, msgId = m.MessageId ?? "", atts
        });
    }
    catch (Exception ex) { return MailFail(ex); }
});
// إجراءات على رسالة: حذف (للمحذوفات) / أرشفة / غير مقروءة / نجمة
app.MapPost("/api/mail/act", async (HttpContext ctx, string? folder, uint uid, string? a) =>
{
    var acc = await GetAcc(ctx); if (acc == null) return Results.Json(new { error = "nolink" }, statusCode: 404);
    try
    {
        using var cts = new CancellationTokenSource(45000); var ct = cts.Token;
        using var im = await Imap(acc, ct);
        var f = await Folder(im, folder, ct); await f.OpenAsync(MailKit.FolderAccess.ReadWrite, ct);
        var u = new MailKit.UniqueId(uid);
        switch (a)
        {
            case "unread": await f.StoreAsync(u, new MailKit.StoreFlagsRequest(MailKit.StoreAction.Remove, MailKit.MessageFlags.Seen) { Silent = true }, ct); break;
            case "read": await f.StoreAsync(u, new MailKit.StoreFlagsRequest(MailKit.StoreAction.Add, MailKit.MessageFlags.Seen) { Silent = true }, ct); break;
            case "flag": await f.StoreAsync(u, new MailKit.StoreFlagsRequest(MailKit.StoreAction.Add, MailKit.MessageFlags.Flagged) { Silent = true }, ct); break;
            case "unflag": await f.StoreAsync(u, new MailKit.StoreFlagsRequest(MailKit.StoreAction.Remove, MailKit.MessageFlags.Flagged) { Silent = true }, ct); break;
            case "trash":
            case "archive":
                MailKit.IMailFolder? dst = null; try { dst = await Folder(im, a, ct); } catch { }
                if (dst != null && dst.FullName != f.FullName) await f.MoveToAsync(new List<MailKit.UniqueId> { u }, new MailKit.MoveRequest(dst), ct);
                else if (a == "trash") { await f.StoreAsync(u, new MailKit.StoreFlagsRequest(MailKit.StoreAction.Add, MailKit.MessageFlags.Deleted) { Silent = true }, ct); await f.ExpungeAsync(ct); }
                else return Results.Json(new { error = "مفيش فولدر أرشيف في الإيميل ده" }, statusCode: 400);
                break;
            default: return Results.Json(new { error = "إجراء مش معروف" }, statusCode: 400);
        }
        await im.DisconnectAsync(true, ct);
        return Results.Json(new { ok = true });
    }
    catch (InvalidOperationException) { return Results.Json(new { error = "الفولدر ده مش موجود في الإيميل" }, statusCode: 404); }
    catch (Exception ex) { return MailFail(ex); }
});
app.MapGet("/api/mail/att", async (HttpContext ctx, string? folder, uint uid, int i) =>
{
    var a = await GetAcc(ctx); if (a == null) return Results.NotFound();
    try
    {
        using var cts = new CancellationTokenSource(60000); var ct = cts.Token;
        using var im = await Imap(a, ct);
        var f = await Folder(im, folder, ct); await f.OpenAsync(MailKit.FolderAccess.ReadOnly, ct);
        var m = await f.GetMessageAsync(new MailKit.UniqueId(uid), ct);
        var p = m.Attachments.ElementAtOrDefault(i); if (p == null) return Results.NotFound();
        var ms = new MemoryStream();
        if (p is MimeKit.MimePart mp) await mp.Content.DecodeToAsync(ms, ct); else if (p is MimeKit.MessagePart mg) await mg.Message.WriteToAsync(ms, ct);
        await im.DisconnectAsync(true, ct);
        var name = p.ContentDisposition?.FileName ?? p.ContentType.Name ?? "attachment";
        return Results.File(ms.ToArray(), p.ContentType.MimeType, name);
    }
    catch (Exception ex) { return MailFail(ex); }
});
app.MapPost("/api/mail/send", async (HttpContext ctx) =>
{
    if (Limited(ctx, "ms" + ((string?)ctx.Items["uid"] ?? ""), 30)) return Results.StatusCode(429);
    var a = await GetAcc(ctx); if (a == null) return Results.Json(new { error = "nolink" }, statusCode: 404);
    var j = await JsonSerializer.DeserializeAsync<JsonElement>(ctx.Request.Body);
    string S(string k) => j.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
    var m = new MimeKit.MimeMessage();
    m.From.Add(new MimeKit.MailboxAddress(a.Name == "" ? a.Email : a.Name, a.Email));
    try
    {
        foreach (var x in InternetAddressList.Parse(S("to").Replace('؛', ',').Replace(';', ','))) m.To.Add(x);
        if (S("cc").Trim() != "") foreach (var x in InternetAddressList.Parse(S("cc").Replace('؛', ',').Replace(';', ','))) m.Cc.Add(x);
    }
    catch { return Results.Json(new { error = "عنوان إيميل مش مظبوط" }, statusCode: 400); }
    if (m.To.Count == 0) return Results.Json(new { error = "اكتب إيميل المستلم" }, statusCode: 400);
    m.Subject = S("subject");
    if (S("inReplyTo") != "") { m.InReplyTo = S("inReplyTo"); m.References.Add(S("inReplyTo")); }
    var body = S("body"); if (a.Sig != "") body += "\n\n-- \n" + a.Sig;
    var bb = new MimeKit.BodyBuilder { TextBody = body };
    var sigHtml = "";
    if (!(j.TryGetProperty("noSigImg", out var ns) && ns.ValueKind == JsonValueKind.True))
    {
        var (sd, st) = await GetSigImg(ctx);
        if (sd != null)
        {
            var lr = bb.LinkedResources.Add("signature" + (st == "image/jpeg" ? ".jpg" : st == "image/gif" ? ".gif" : ".png"), sd, MimeKit.ContentType.Parse(st));
            lr.ContentId = MimeKit.Utils.MimeUtils.GenerateMessageId();
            sigHtml = "<div style=\"margin-top:12px\"><img src=\"cid:" + lr.ContentId + "\" alt=\"signature\" style=\"max-width:480px;height:auto;display:block\"></div>";
        }
    }
    bb.HtmlBody = "<div dir=\"auto\" style=\"font-family:Tahoma,Arial,sans-serif;white-space:pre-wrap\">" + System.Net.WebUtility.HtmlEncode(body) + "</div>" + sigHtml + (S("quote") != "" ? "<br><blockquote style=\"border-inline-start:3px solid #ccc;margin:0;padding:0 10px;color:#555\">" + S("quote") + "</blockquote>" : "");
    long tot = 0;
    if (j.TryGetProperty("files", out var fs) && fs.ValueKind == JsonValueKind.Array)
        foreach (var f in fs.EnumerateArray())
        {
            var data = Convert.FromBase64String(f.GetProperty("data").GetString() ?? ""); tot += data.Length;
            if (tot > 20 * 1024 * 1024) return Results.Json(new { error = "المرفقات أكبر من 20 ميجا" }, statusCode: 413);
            bb.Attachments.Add(f.GetProperty("name").GetString() ?? "file", data);
        }
    m.Body = bb.ToMessageBody();
    try
    {
        using var cts = new CancellationTokenSource(90000); var ct = cts.Token;
        using (var sm = new MailKit.Net.Smtp.SmtpClient { Timeout = 60000 })
        {
            await sm.ConnectAsync(a.SmtpHost, a.SmtpPort, a.SmtpPort == 465 ? MailKit.Security.SecureSocketOptions.SslOnConnect : MailKit.Security.SecureSocketOptions.StartTlsWhenAvailable, ct);
            if (a.Pass.StartsWith(OAuthMark)) await sm.AuthenticateAsync(new MailKit.Security.SaslMechanismOAuth2(a.Login, a.Pass[OAuthMark.Length..]), ct);
            else await sm.AuthenticateAsync(a.Login, a.Pass, ct);
            await sm.SendAsync(new MailKit.SendRequest(m), ct); await sm.DisconnectAsync(true, ct);
        }
        // Gmail و Outlook بيحفظوا في المرسل لوحدهم. الباقي نحفظ نسخة في المرسل
        var h = a.SmtpHost.ToLowerInvariant();
        if (!h.Contains("gmail") && !h.Contains("office365") && !h.Contains("outlook"))
            try { using var im = await Imap(a, ct); var sf = await Folder(im, "sent", ct); await sf.AppendAsync(new MailKit.AppendRequest(m, MailKit.MessageFlags.Seen), ct); await im.DisconnectAsync(true, ct); } catch { }
        return Results.Json(new { ok = true });
    }
    catch (Exception ex) { return MailFail(ex); }
});

app.Run();

record MailAcc(string Email, string Name, string ImapHost, int ImapPort, string SmtpHost, int SmtpPort, string Login, string Pass, string Sig);
