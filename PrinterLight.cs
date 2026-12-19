using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MyTgBot;

internal sealed class PrinterLight(HttpClient http, string config)
{
    private readonly SemaphoreSlim gate = new(1,1);
    private record Settings(string entity,string token);
    private record Lamp(bool On,int? Percent);
    private Settings Load()
    {
        var c=JsonSerializer.Deserialize<Settings>(File.ReadAllText(config));
        if(c==null || !Regex.IsMatch(c.entity,@"^light\.[a-z0-9_]+$") || string.IsNullOrEmpty(c.token))
            throw new InvalidDataException();
        return c;
    }
    private async Task<HttpResponseMessage> Api(Settings c,string path,object? body,CancellationToken ct)
    {
        using var req=new HttpRequestMessage(body==null?HttpMethod.Get:HttpMethod.Post,"http://127.0.0.1:8123/api/"+path);
        req.Headers.Authorization=new AuthenticationHeaderValue("Bearer",c.token);
        if(body!=null) req.Content=JsonContent.Create(body);
        var response=await http.SendAsync(req,ct);
        if(!response.IsSuccessStatusCode){response.Dispose();throw new HttpRequestException();}
        return response;
    }
    private async Task<Lamp> State(Settings c,CancellationToken ct)
    {
        using var response=await Api(c,"states/"+c.entity,null,ct);
        using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var root=json.RootElement;
        var state=root.GetProperty("state").GetString();
        if(state is not ("on" or "off")) throw new InvalidDataException();
        int? pct=null;
        if(root.GetProperty("attributes").TryGetProperty("brightness",out var b) &&
            b.ValueKind==JsonValueKind.Number && b.TryGetInt32(out int value))
            pct=(int)Math.Round(value*100/255d);
        return new(state=="on",pct);
    }
    private async Task Set(Settings c,bool on,int? pct,CancellationToken ct)
    {
        var body=new Dictionary<string,object>{{"entity_id",c.entity}};
        if(pct!=null) body["brightness_pct"]=pct.Value;
        using var response=await Api(c,on?"services/light/turn_on":"services/light/turn_off",body,ct);
    }
    internal async Task<string> Command(string cmd,string arg,CancellationToken ct)
    {
        int? pct=null;
        if(cmd=="/brightness")
        {
            if(!int.TryParse(arg.Trim().TrimEnd('%'),out var value)||value is <1 or >100)
                return "Укажи яркость от 1 до 100, например /brightness 75. Выключить — /light_off.";
            pct=value;
        }
        await gate.WaitAsync(ct);
        try
        {
            if(!File.Exists(config)) return "Лампа ещё не привязана к боту.";
            var c=Load();
            if(cmd is "/light_on" or "/light_off" or "/brightness")
            {
                await Set(c,cmd!="/light_off",pct,ct);
                await Task.Delay(500,ct);
            }
            var s=await State(c,ct);
            return !s.On?"Свет выключен.":s.Percent is int p?$"Свет включён. Яркость {p}%.":"Свет включён.";
        }
        catch(Exception) when(!ct.IsCancellationRequested){return "Не удалось проверить лампу. Проверь Home Assistant и питание.";}
        finally{gate.Release();}
    }
    internal async Task<(byte[] Bytes,string? Note)> Snapshot(Func<Task<byte[]>> capture,CancellationToken ct)
    {
        if(!File.Exists(config)) return (await capture(),null);
        await gate.WaitAsync(ct);
        Settings? restore=null;
        string? note=null;
        byte[] bytes;
        try
        {
            try
            {
                var c=Load();
                if(!(await State(c,ct)).On)
                {
                    restore=c;
                    await Set(c,true,null,ct);
                    await Task.Delay(1600,ct);
                    if(!(await State(c,ct)).On) note="Не удалось подтвердить включение подсветки.";
                }
            }
            catch(Exception) when(!ct.IsCancellationRequested){note="Подсветка недоступна. Снимок сделан как есть.";}
            bytes=await capture();
        }
        finally
        {
            if(restore!=null)
            {
                try
                {
                    using var timeout=new CancellationTokenSource(9000);
                    await Set(restore,false,null,timeout.Token);
                    await Task.Delay(500,timeout.Token);
                    if((await State(restore,timeout.Token)).On) note="Свет остался включён. Проверь /light.";
                }
                catch(Exception){note="Не удалось подтвердить выключение. Проверь /light.";}
            }
            gate.Release();
        }
        return (bytes,note);
    }
}
