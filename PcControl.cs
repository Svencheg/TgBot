using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.ReplyMarkups;
namespace MyTgBot;

internal sealed class PcControl(long owner)
{
    private readonly object gate = new();
    private DateTime last;
    private bool codex;
    private string session = "";
    private (string Target, string Nonce, DateTime Until, string Session)? pending;
    private (string Session, DateTime Until)? shutdown;
    private bool Online => DateTime.UtcNow - last < TimeSpan.FromSeconds(20);
    internal bool IsOwner(long id) => owner > 0 && id == owner;
    internal string Status()
    {
        lock (gate) return "Сервер Debian и бот работают.\n" + (!Online
            ? "Нет сигнала от Windows. ПК выключен, загружается или помощник недоступен."
            : "Windows: сеанс активен.\nCodex: " + (codex ? "процесс запущен." : "процесс не найден."));
    }
    internal string? Prepare(string target)
    {
        lock (gate)
        {
            if (target is not ("pc" or "server") || target == "pc" && !Online) return null;
            var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(12));
            pending = (target, nonce, DateTime.UtcNow.AddSeconds(45), session);
            return nonce;
        }
    }
    internal bool Confirm(string target, string nonce)
    {
        lock (gate)
        {
            if (pending is not { } p || p.Target != target || p.Nonce != nonce) return false;
            pending = null;
            return DateTime.UtcNow <= p.Until && (target == "server" || Online && p.Session == session);
        }
    }
    internal async Task Request(ITelegramBotClient bot, string target, CancellationToken ct)
    {
        var nonce = Prepare(target);
        if (nonce == null) { await bot.SendMessage(owner, Status(), cancellationToken:ct); return; }
        bool pc = target == "pc";
        var text = pc ? "Выключить только ПК SvenPC? Сохрани открытые документы. Ноутбук останется включён."
            : "Выключить ноутбук Debian? Бот, /wake и службы принтера остановятся. Не выключай во время печати. Для возврата потребуется включить ноутбук вручную.";
        await bot.SendMessage(owner, text + "\nПодтверждение действует 45 секунд.", replyMarkup:
            new InlineKeyboardMarkup(new[] {
                InlineKeyboardButton.WithCallbackData(pc ? "Выключить ПК" : "Выключить сервер", $"power:{target}:{nonce}"),
                InlineKeyboardButton.WithCallbackData("Отмена", $"power:cancel:{nonce}") }), cancellationToken:ct);
    }
    internal async Task Callback(ITelegramBotClient bot, int id, string data, CancellationToken ct)
    {
        var parts=data.Split(':');
        if (parts.Length != 3) return;
        var target=parts[1];
        if (target=="cancel")
        {
            lock(gate) if(pending?.Nonce==parts[2]) pending=null;
            await bot.EditMessageText(owner,id,"Отменено.",cancellationToken:ct);
            return;
        }
        if (!Confirm(target,parts[2]))
        {
            await bot.SendMessage(owner,"Подтверждение устарело или ПК недоступен. Повтори команду.",cancellationToken:ct);
            return;
        }
        if (target=="pc")
        {
            lock(gate) shutdown=(session,DateTime.UtcNow.AddSeconds(15));
            await bot.EditMessageText(owner,id,"Запрос выключения Windows поставлен в очередь на 15 секунд.",cancellationToken:ct);
            return;
        }
        await bot.EditMessageText(owner,id,"Запрашиваю штатное выключение ноутбука Debian. ПК не выключаю.",cancellationToken:ct);
        try
        {
            using var proc=Process.Start(new ProcessStartInfo("/usr/bin/systemctl","--no-ask-password poweroff"){UseShellExecute=false})!;
            await proc.WaitForExitAsync(ct);
            if(proc.ExitCode==0) return;
        }
        catch(Exception) when(!ct.IsCancellationRequested) { }
        await bot.SendMessage(owner,"Debian не принял запрос выключения. Проверь права и активные сеансы.",cancellationToken:ct);
    }
    internal string Tick(string sid, bool running)
    {
        lock(gate)
        {
            last=DateTime.UtcNow;
            session=sid;
            codex=running;
            if(shutdown is not { } request) return "ok";
            shutdown=null;
            return request.Session==sid && request.Until>=last ? "shutdown" : "ok";
        }
    }
    internal async Task Run(ITelegramBotClient bot, CancellationToken ct)
    {
        using var cert=X509Certificate2.CreateFromPemFile("pc/cert.pem","pc/key.pem");
        var key=Convert.FromHexString(File.ReadAllText("pc/token").Trim());
        var listener=new TcpListener(IPAddress.Parse("192.168.10.25"),19443);
        var statePath="pc/last-session";
        var notified=File.Exists(statePath)?File.ReadAllText(statePath):"";
        var notifiedCodex=false;
        var initial=true;
        while(!ct.IsCancellationRequested)
        {
            try
            {
                listener.Start(8);
                using var tcp=await listener.AcceptTcpClientAsync(ct);
                if(((IPEndPoint)tcp.Client.RemoteEndPoint!).Address.ToString()!="192.168.10.175") continue;
                using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(5000);
                var token=deadline.Token;
                using var ssl=new SslStream(tcp.GetStream());
                await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions{ServerCertificate=cert},token);
                var frame=new byte[49];
                await ssl.ReadExactlyAsync(frame,token);
                if(!CryptographicOperations.FixedTimeEquals(key,frame.AsSpan(0,32))) continue;
                if(frame[48]==2) { await ssl.WriteAsync(new byte[]{2},token); continue; }
                if(frame[48]>1) continue;
                var sid=Convert.ToHexString(frame,32,16);
                bool up=frame[48]==1;
                var action=Tick(sid,up);
                await ssl.WriteAsync(new byte[]{action=="shutdown"?(byte)1:(byte)0},token);
                if(action=="shutdown")
                {
                    var ack=new byte[1];
                    await ssl.ReadExactlyAsync(ack,token);
                    await bot.SendMessage(owner,ack[0]==1?"Windows приняла запрос выключения.":"Ошибка выключения Windows.",cancellationToken:ct);
                }
                if(sid!=notified)
                {
                    await bot.SendMessage(owner,"🟢 SvenPC: выполнен вход в Windows.",cancellationToken:ct);
                    File.WriteAllText(statePath,sid);
                    notified=sid;
                    notifiedCodex=false;
                }
                else if(initial) notifiedCodex=up;
                initial=false;
                if(up && !notifiedCodex)
                    await bot.SendMessage(owner,"🟢 SvenPC: процесс Codex запущен.",cancellationToken:ct);
                notifiedCodex=up;
            }
            catch(Exception e) when(!ct.IsCancellationRequested)
            {
                Console.Error.WriteLine("PC status: "+e.GetType().Name);
                await Task.Delay(2000,ct);
            }
        }
        listener.Stop();
    }
}
