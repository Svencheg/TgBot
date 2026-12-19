using System.Net;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace MyTgBot;

internal static class BotSelfTest
{
    internal static async Task<int> RunAsync(bool includeVoice = false)
    {
        var temp = Path.Combine(Path.GetTempPath(), "tgbot-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        int checks = 0;
        void Is(bool ok, string check)
        {
            if (!ok) throw new InvalidOperationException(check);
            checks++;
            Console.WriteLine("OK " + check);
        }

        try
        {
            var secrets = Path.Combine(temp, "secrets.txt");
            await File.WriteAllTextAsync(secrets, "BOT_TOKEN=fake\nBOT_ALLOWED_USER_IDS=10, 20\nPRINTER_CONTROL=false\n");
            var cfg = BotSettings.Read(secrets, name => name == "BOT_TOKEN" ? "env" : null);
            Is(cfg.BotToken == "env" && cfg.GeminiKey == null && cfg.AllowedUsers.SetEquals([10, 20])
                && !cfg.PrinterControl, "env precedence, allowlist, optional Gemini, control off by default");
            Is(TelegramApp.ParseCommand(" /ASK@BotName\nПривет ") == ("/ask", "Привет"), "Telegram command parsing");
            var split = TelegramApp.SplitMessage(new string('a', 3799) + "🌟" + new string('b', 5000)).ToArray();
            Is(split.Length == 3 && split[0].Length == 3799 && split[1].StartsWith("🌟"), "split long Telegram text without breaking emoji");

            using var db = new DatabaseService(Path.Combine(temp, "test.db"));
            db.AddTask(10, "Проверка", DateTime.UtcNow.AddMinutes(15));
            var task = db.GetActiveTasks(10).Single();
            Is(!db.DeleteTask(20, task.Id) && !db.SnoozeTask(20, task.Id, 15) &&
                !db.MarkTaskCompleted(20, task.Id) && db.GetActiveTasks(10).Count == 1, "task mutations are scoped to owner");
            Is(db.SnoozeTask(10, task.Id, 15) && db.MarkTaskCompleted(10, task.Id) &&
                db.GetActiveTasks(10).Count == 0, "reminder operations still work");
            var offline = new DummyIntentService();
            Is((await offline.AnalyzeMessageAsync("999999999999999999999м Нет", [], 0)).Intent == UserIntent.Help,
                "oversized reminder duration rejected");

            string state = "printing", file = "test.gcode";
            double duration = 42;
            var moonFake = new FakeHttp((r, _) => Task.FromResult(
                r.RequestUri!.AbsolutePath == "/server/files/list"
                ? Json("""{"result":[{"path":"sub/part 1.gcode","size":12,"modified":1},{"path":"printer.cfg","size":1,"modified":2}]}""")
                : r.RequestUri.AbsolutePath == "/server/files/upload"
                ? Json("""{"item":{"root":"gcodes","path":"new.gcode"},"print_started":false}""")
                : r.Method == HttpMethod.Get
                ? Json(JsonSerializer.Serialize(new { result = new { status = new {
                    webhooks = new { state = "ready" },
                    print_stats = new { state, filename = file, print_duration = duration },
                    display_status = new { progress = 0.42 },
                    extruder = new { temperature = 200, target = 205 },
                    heater_bed = new { temperature = 55, target = 60 }
                } } }))
                : Json("{\"result\":\"ok\"}")));
            using var moonHttp = new HttpClient(moonFake);
            var moon = new MoonrakerService(moonHttp, new Uri("http://mock-printer.local/"), "printer-test-key");
            var readOnly = new PrinterControls(moon, false);
            var controls = new PrinterControls(moon, true);
            Is((await readOnly.RunAsync("/printer", "", 10, default)).Contains("42") &&
                (await readOnly.RunAsync("/pause", "", 10, default)).Contains("выключено") &&
                moonFake.Requests.All(x => x.Method == "GET"), "printer status with progress; read-only sends no POST");
            Is(moonFake.Requests[0].Key == "printer-test-key", "Moonraker API key header");
            await controls.RunAsync("/pause", "", 10, default);
            Is(moonFake.Requests.Last().Path == "/printer/print/pause", "pause endpoint");
            state = "paused";
            await controls.RunAsync("/resume", "", 10, default);
            Is(moonFake.Requests.Last().Path == "/printer/print/resume", "resume endpoint");
            string code = (await controls.RunAsync("/cancel", "", 10, default)).Split(' ').Last().TrimEnd('.');
            await controls.RunAsync("/cancel_confirm", code, 20, default);
            Is(moonFake.Requests.Last().Method == "GET", "cancel code cannot be used by another user");
            file = "different.gcode";
            await controls.RunAsync("/cancel_confirm", code, 10, default);
            Is(moonFake.Requests.Last().Method == "GET", "cancel confirmation does not cancel a different file");
            code = (await controls.RunAsync("/cancel", "", 10, default)).Split(' ').Last().TrimEnd('.');
            await controls.RunAsync("/cancel_confirm", code, 10, default);
            Is(moonFake.Requests.Last().Path == "/printer/print/cancel", "confirmed cancel endpoint");
            await controls.RunAsync("/cancel_confirm", code, 10, default);
            Is(moonFake.Requests.Last().Method == "GET", "cancel confirmation is single-use");

            var selected = (await moon.FilesAsync(default)).Single();
            Is(selected.Path == "sub/part 1.gcode", "file picker filters and preserves nested paths");
            try { await moon.StartAsync(selected, default); throw new InvalidOperationException("busy start"); }
            catch (MoonrakerException) { Is(moonFake.Requests.Last().Method == "GET", "busy printer rejects new print"); }
            state = "standby";
            await moon.StartAsync(selected, default);
            Is(moonFake.Requests.Last().Path == "/printer/print/start", "confirmed idle start reaches Moonraker");
            using var sampleFile = new MemoryStream(Encoding.UTF8.GetBytes(";test"));
            var uploaded = await moon.UploadAsync("sample.gcode", sampleFile, default);
            Is(uploaded == "new.gcode" && moonFake.Requests.Last().Path == "/server/files/upload" &&
                !moonFake.Requests.Last().Body.Contains("name=\"print\""), "upload uses file endpoint without starting print");
            state = "paused";
            var clock = new TestClock(DateTimeOffset.UnixEpoch);
            var expiryControls = new PrinterControls(moon, true, clock);
            code = (await expiryControls.RunAsync("/cancel", "", 10, default)).Split(' ').Last().TrimEnd('.');
            clock.Now = clock.Now.AddSeconds(31);
            await expiryControls.RunAsync("/cancel_confirm", code, 10, default);
            Is(moonFake.Requests.Last().Method == "GET", "expired cancellation sends no POST");

            var llm = new FakeHttp((_, _) => Task.FromResult(Json(
                "{\"choices\":[{\"message\":{\"content\":\"/cancel\",\"tool_calls\":[{\"id\":\"ignored\"}]}}]}")));
            using var localHttp = new HttpClient(llm);
            var local = new LocalChatService(localHttp, "http://mock-model.local/v1", "test-model", "model-test-key");
            var telegram = new FakeHttp((_, _) => Task.FromResult(Json(
                "{\"ok\":true,\"result\":{\"message_id\":1,\"date\":1,\"chat\":{\"id\":10,\"type\":\"private\"},\"text\":\"ok\"}}")));
            using var telegramHttp = new HttpClient(telegram);
            var bot = new TelegramBotClient("123456789:abcdefghijklmnopqrstuvwxyz123456789", telegramHttp);
            var router = new TelegramApp(new HashSet<long> { 10 }, db, controls, local, null);
            var before = moonFake.Requests.Count;
            await router.HandleAsync(bot, Message(20, "/printer"), default);
            await router.HandleAsync(bot, Message(10, "/printer", ChatType.Group), default);
            Is(moonFake.Requests.Count == before && telegram.Requests.Count == 0, "Telegram denies unlisted users and groups");
            await router.HandleAsync(bot, Message(20, "/id"), default);
            Is(telegram.Requests.Last().Body.Contains("20"), "Telegram /id works before whitelisting");
            await router.HandleAsync(bot, Message(10, "/printer"), default);
            Is(moonFake.Requests.Count == before + 1 && telegram.Requests.Last().Body.Length > 10, "authorized /printer reaches mock Moonraker and mock Telegram");
            before = moonFake.Requests.Count;
            await router.HandleAsync(bot, Message(10, "/ask Тест"), default);
            await router.HandleAsync(bot, Message(10, "ещё вопрос"), default);
            Is(moonFake.Requests.Count == before && llm.Requests.Last().Path == "/v1/chat/completions" &&
                llm.Requests.Last().Key == "Bearer model-test-key", "model command-looking answer never reaches printer");
            Is(JsonDocument.Parse(llm.Requests.Last().Body).RootElement.GetProperty("messages").GetArrayLength() >= 3,
                "local model receives conversation history");
            await router.HandleAsync(bot, Message(10, "/reset"), default);
            await router.HandleAsync(bot, Message(10, "/ask новый чат"), default);
            Is(JsonDocument.Parse(llm.Requests.Last().Body).RootElement.GetProperty("messages").GetArrayLength() <= 2,
                "local conversation reset");
            string testIntent = "Chat";
            int modelLists = 0;
            bool geminiUsedHeader = true;
            var geminiFake = new FakeHttp((r, _) =>
            {
                geminiUsedHeader &= r.Headers.TryGetValues("x-goog-api-key", out var key) &&
                    key.First() == "test-key" && !r.RequestUri!.Query.Contains("key");
                if (r.Method == HttpMethod.Get)
                {
                    if (++modelLists == 1) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                    return Task.FromResult(Json(JsonSerializer.Serialize(new { models = new[] {
                        new { name = "models/test-flash", supportedGenerationMethods = new[] { "generateContent" } }
                    } })));
                }
                return Task.FromResult(Json(JsonSerializer.Serialize(new { candidates = new[] {
                    new { content = new { parts = new[] {
                        new { text = JsonSerializer.Serialize(new { intent = testIntent, replyMessage = "Успех" }) }
                    } } }
                } })));
            });
            using var geminiHttp = new HttpClient(geminiFake);
            var gemini = new GeminiIntentService(geminiHttp, "test-key");
            await gemini.AnalyzeMessageAsync("Привет", [], 0);
            var recovered = await gemini.AnalyzeMessageAsync("Привет", [], 0);
            Is(recovered.ReplyMessage == "Успех" && modelLists == 2 && geminiUsedHeader,
                "Gemini recovers after temporary model-list failure; key stays out of URLs");
            var cloudRouter = new TelegramApp(new HashSet<long> { 10 }, db, controls, null, gemini);
            testIntent = "PrinterStatus";
            before = moonFake.Requests.Count;
            await cloudRouter.HandleAsync(bot, Message(10, "Как поживает принтер?"), default);
            Is(moonFake.Requests.Count > before && moonFake.Requests.Skip(before).All(r => r.Method == "GET"),
                "Gemini status intent reads printer through the button handler");
            testIntent = "Chat";
            var pc = new PcControl(10);
            Is(pc.IsOwner(10) && !pc.IsOwner(20) && pc.Prepare("pc")==null, "offline PC cannot queue shutdown");
            pc.Tick("one",true);
            var first=pc.Prepare("pc")!;
            Is(!pc.Confirm("server",first) && !pc.Confirm("pc","invalid"), "different device and invalid confirmation rejected");
            pc.Tick("two",false);
            Is(!pc.Confirm("pc",first), "stale session rejected");
            var second=pc.Prepare("server")!;
            Is(pc.Confirm("server",second) && !pc.Confirm("server",second), "server confirmation single use");
            var third=pc.Prepare("pc")!;
            Is(pc.Confirm("pc",third) && !pc.Confirm("pc",third), "PC confirmation single use");
            var ollamaFake = new FakeHttp((_,_)=>Task.FromResult(Json(JsonSerializer.Serialize(new {
                message = new { content = JsonSerializer.Serialize(new {intent="PrinterStatus",replyMessage="Статус"}) }
            }))));
            using var ollamaHttp = new HttpClient(ollamaFake);
            var testLocal = new LocalChatService(ollamaHttp,"http://mock-model.local/v1","test");
            var talkApp = new TelegramApp(new HashSet<long>{10},db,controls,null,null,ollama:testLocal,pc:pc);
            await talkApp.HandleAsync(bot,Message(10,"/talk"),default);
            before=moonFake.Requests.Count;
            await talkApp.HandleAsync(bot,Message(10,"Как поживает принтер?"),default);
            Is(ollamaFake.Requests.Count==1 && ollamaFake.Requests[0].Path=="/api/chat" && moonFake.Requests.Count>before, "talk uses local JSON action");
            await talkApp.HandleAsync(bot,Message(10,"/stop"),default);
            await talkApp.HandleAsync(bot,Message(10,"Как поживает принтер?"),default);
            Is(ollamaFake.Requests.Count==1,"stop disconnects Ollama");
            var lightPath = Path.Combine(temp, "light.json");
            File.WriteAllText(lightPath, JsonSerializer.Serialize(new {entity="light.desk", token="test"}));
            bool lightOn=false;
            var fakeLight=new FakeHttp((r,_)=>{
                if(r.Method==HttpMethod.Post) lightOn=r.RequestUri!.AbsolutePath.EndsWith("turn_on");
                return Task.FromResult(Json(JsonSerializer.Serialize(new {state=lightOn?"on":"off", attributes=new {brightness=128}})));
            });
            using var lightHttp=new HttpClient(fakeLight);
            var light=new PrinterLight(lightHttp,lightPath);
            await light.Command("/brightness","101",default);
            Is(fakeLight.Requests.Count==0,"invalid brightness rejected");
            await light.Command("/brightness","50",default);
            Is(lightOn && fakeLight.Requests[0].Body.Contains("brightness_pct") && fakeLight.Requests[0].Key=="Bearer test","brightness service");
            await light.Snapshot(()=>Task.FromResult(new byte[]{1}),default);
            Is(lightOn && fakeLight.Requests.Count(r=>r.Method=="POST")==1,"lit workspace unchanged");
            lightOn=false;
            try { await light.Snapshot(()=>throw new IOException(),default); } catch(IOException) {}
            Is(!lightOn && fakeLight.Requests.Count(r=>r.Method=="POST")==3,"lamp restored after camera failure");
            var snapshot=await light.Snapshot(()=>Task.FromResult(new byte[]{lightOn?(byte)1:(byte)0}),default);
            Is(!lightOn && snapshot.Bytes[0]==1 && snapshot.Note==null,"temporary light for photo");
            if (includeVoice)
            {
                var ffmpeg = Environment.GetEnvironmentVariable("STT_FFMPEG") ?? "ffmpeg";
                var samplePath = Path.Combine(temp, "sample.ogg");
                var generate = new ProcessStartInfo(ffmpeg) { UseShellExecute = false };
                foreach (var arg in new[] { "-nostdin", "-loglevel", "error", "-f", "lavfi", "-i",
                    "sine=frequency=440:duration=0.25", "-c:a", "libopus", "-f", "ogg", samplePath })
                    generate.ArgumentList.Add(arg);
                using (var fixture = Process.Start(generate)!)
                {
                    using var fixtureTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    try { await fixture.WaitForExitAsync(fixtureTimeout.Token); }
                    catch (OperationCanceledException) { fixture.Kill(entireProcessTree: true); throw; }
                    Is(fixture.ExitCode == 0, "FFmpeg creates Ogg/Opus fixture");
                }
                var sample = await File.ReadAllBytesAsync(samplePath);

                string whisperText = "Проверка голосового";
                bool whisperWav = false;
                bool whisperFail = false;
                var whisper = new FakeHttp(async (request, ct) =>
                {
                    var bits = await request.Content!.ReadAsByteArrayAsync(ct);
                    var wire = Encoding.Latin1.GetString(bits);
                    int riff = wire.IndexOf("RIFF", StringComparison.Ordinal);
                    whisperWav = riff >= 0 && wire.Substring(riff + 8, 4) == "WAVE" &&
                        wire.Contains("audio/wav") && wire.Contains("response_format") && wire.Contains("\r\nru\r\n");
                    return whisperFail ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) :
                        Json(JsonSerializer.Serialize(new { text = whisperText }));
                });
                using var whisperHttp = new HttpClient(whisper);
                var speech = SpeechConfig.Parse("http://192.168.1.20:8080/inference", null, ffmpeg);
                Is(speech.Language == "ru" && cfg.Speech == null, "STT is opt-in and defaults to Russian");
                bool rejectedPublic = false;
                try { SpeechConfig.Parse("https://8.8.8.8/inference", "ru", ffmpeg); }
                catch (ArgumentException) { rejectedPublic = true; }
                Is(rejectedPublic, "STT rejects a public endpoint");

                var voiceTelegram = new FakeHttp((r, _) =>
                {
                    var path = r.RequestUri!.AbsolutePath;
                    if (path.EndsWith("/getFile", StringComparison.OrdinalIgnoreCase))
                        return Task.FromResult(Json(JsonSerializer.Serialize(new { ok = true, result = new
                        {
                            file_id = "voice-token", file_unique_id = "voice-unique", file_path = "voice/sample.oga",
                            file_size = sample.Length
                        } })));
                    if (path.EndsWith("/voice/sample.oga"))
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(sample) });
                    return Task.FromResult(Json(
                        "{\"ok\":true,\"result\":{\"message_id\":1,\"date\":1,\"chat\":{\"id\":10,\"type\":\"private\"}}}"));
                });
                using var voiceTelegramHttp = new HttpClient(voiceTelegram);
                var voiceBot = new TelegramBotClient("123456789:abcdefghijklmnopqrstuvwxyz123456789", voiceTelegramHttp);
                var stt = new VoiceTranscriptionService(whisperHttp, speech);
                var voiceApp = new TelegramApp(new HashSet<long>{10}, db, controls, local, gemini, stt);
                await voiceApp.HandleAsync(voiceBot, VoiceMessage(20, 1, sample.Length), default);
                await voiceApp.HandleAsync(voiceBot, VoiceMessage(10, 1, sample.Length, ChatType.Group), default);
                Is(voiceTelegram.Requests.Count == 0 && whisper.Requests.Count == 0, "unauthorized voices are not downloaded");
                await voiceApp.HandleAsync(voiceBot, VoiceMessage(10, 121, sample.Length), default);
                Is(voiceTelegram.Requests.Count == 1 && whisper.Requests.Count == 0, "long voices rejected before download");
                await voiceApp.HandleAsync(voiceBot, VoiceMessage(10, 1, sample.Length), default);
                Is(whisperWav && whisper.Requests.Last().Path == "/inference" &&
                    voiceTelegram.Requests.Any(x => x.Path.EndsWith("/voice/sample.oga")), "Telegram download, real WAV conversion, Whisper multipart");
                var sent = JsonDocument.Parse(voiceTelegram.Requests.Last().Body).RootElement.GetProperty("text").GetString();
                var prompt = JsonDocument.Parse(llm.Requests.Last().Body).RootElement.GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString();
                Is(sent!.Contains("Распознал: " + whisperText) && prompt == whisperText, "transcript goes to the local model and back to Telegram");

                whisperText = "/pause";
                int moonBefore = moonFake.Requests.Count, llmBefore = llm.Requests.Count;
                await voiceApp.HandleAsync(voiceBot, VoiceMessage(10, 1, sample.Length), default);
                Is(moonFake.Requests.Count == moonBefore && llm.Requests.Count == llmBefore,
                    "voice transcript cannot execute a slash command");
                whisperText = "Обычная фраза";
                var voiceWithoutModel = new TelegramApp(new HashSet<long>{10}, db, controls, null, gemini, stt);
                int geminiBefore = geminiFake.Requests.Count;
                await voiceWithoutModel.HandleAsync(voiceBot, VoiceMessage(10, 1, sample.Length), default);
                Is(geminiFake.Requests.Count == geminiBefore, "voice does not fall back to Gemini");
                var queue = new VoiceUpdateQueue(voiceApp, new HashSet<long>{10}, true);
                await queue.DispatchAsync(voiceBot, VoiceMessage(20, 1, sample.Length), default);
                await queue.DispatchAsync(voiceBot, VoiceMessage(10, 1, sample.Length), default);
                await queue.DispatchAsync(voiceBot, VoiceMessage(10, 1, sample.Length), default);
                await queue.DispatchAsync(voiceBot, VoiceMessage(10, 1, sample.Length), default);
                sent = JsonDocument.Parse(voiceTelegram.Requests.Last().Body).RootElement.GetProperty("text").GetString();
                Is(sent!.Contains("Очередь"), "voice queue is bounded");
                before = moonFake.Requests.Count;
                await queue.DispatchAsync(voiceBot, Message(10, "/printer"), default);
                Is(moonFake.Requests.Count == before + 1, "queued voices do not block typed printer status");
                whisperFail = true;
                await voiceApp.HandleAsync(voiceBot, VoiceMessage(10, 1, sample.Length), default);
                sent = JsonDocument.Parse(voiceTelegram.Requests.Last().Body).RootElement.GetProperty("text").GetString();
                Is(sent!.Contains("HTTP 503") && llm.Requests.Count == llmBefore, "STT failure tells user without invoking the model");
            }
            Console.WriteLine($"Passed: {checks}. No live services contacted.");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
        finally { Directory.Delete(temp, recursive: true); }
    }

    private static Update Message(long who, string text, ChatType type = ChatType.Private) => new()
    {
        Message = new Message
        {
            Id = 1, Chat = new Chat { Id = who, Type = type },
            From = new User { Id = who, FirstName = "Test" }, Text = text
        }
    };

    private static Update VoiceMessage(long who, int seconds, long bytes, ChatType type = ChatType.Private) => new()
    {
        Message = new Message
        {
            Id = 1, Chat = new Chat { Id = who, Type = type },
            From = new User { Id = who, FirstName = "Test" },
            Voice = new Voice { FileId = "voice-token", FileUniqueId = "voice-unique", Duration = seconds, FileSize = bytes }
        }
    };

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
    { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed record Call(string Method, string Path, string Body, string? Key);
    private sealed class FakeHttp(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        internal List<Call> Requests { get; } = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
        {
            Requests.Add(new(req.Method.Method, req.RequestUri!.AbsolutePath,
                req.Content == null ? "" : await req.Content.ReadAsStringAsync(token),
                req.Headers.TryGetValues("X-Api-Key", out var key) ? key.First() : req.Headers.Authorization?.ToString()));
            return await respond(req, token);
        }
    }

    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
