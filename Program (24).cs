using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace RealtimeServer
{
    sealed class Conn
    {
        public TcpClient Tcp;
        public string Ip;
        public Channel<string> Out = Channel.CreateBounded<string>(new BoundedChannelOptions(1000) { FullMode = BoundedChannelFullMode.DropOldest });
        public User User;
        public Channel<string> Cmd = Channel.CreateBounded<string>(new BoundedChannelOptions(64) { FullMode = BoundedChannelFullMode.DropWrite });
        public long LastSeen = Environment.TickCount64;
        public double Tokens = 30;
        public long TokenTime = Environment.TickCount64;
        public double VoiceTokens = 80;
        public long VoiceTime = Environment.TickCount64;
        public int Authing;
        public volatile bool Dead;
    }

    sealed class User
    {
        public int Id, Code, AvatarVer, Coins;
        public bool Glow, Banned;
        public long VoiceKey, VoiceSeen, VoiceTime = Environment.TickCount64;
        public IPEndPoint VoiceEp;
        public double VoiceTokens = 80;
        public long AwayAt;
        public string Name = "", Role = "user", Device = "", Token = "";
        public string[] SlotName = new string[4] { "", "", "", "" };
        public string[] SlotStatus = new string[4] { "", "", "", "" };
        public Dictionary<int, string> Blocked = new Dictionary<int, string>();
        public Conn Conn;
        public int LobbyId;
        public bool Ready, Mic, Watch, Dirty;
        public int Vote, GameId;
        public bool IsBot;
        public long VoteUntil;
        public long DropAt;
        public long LastVerify = Environment.TickCount64;
        public string Gone = "";
        public int JoinFails;
        public long JoinFailTime;
    }

    sealed class Lobby
    {
        public int Id;
        public string Name = "", Code = "", Pass = "";
        public int Owner;
        public bool InGame, Starting;
        public long StartingAt;
        public List<int> Members = new List<int>();
        public HashSet<int> Banned = new HashSet<int>();
    }

    sealed class Seat
    {
        public int Uid;
        public bool Bot, Alive = true;
        public string Name = "", Role = "user";
        public int AvatarVer;
        public bool Glow;
        public List<int> Hand = new List<int>();
        public int Strikes, Place;
        public long BotAt, BotNopeAt;
        public int BotPlays;
        public int[] Peek;
        public long PeekEnds;
    }

    sealed class GEvent
    {
        public int Seq, S, C, X;
        public string K = "";
    }

    sealed class GChat
    {
        public int Seq, S;
        public string Text = "";
    }

    sealed class Game
    {
        public int Id, LobbyId;
        public List<Seat> Seats = new List<Seat>();
        public List<int> Deck = new List<int>();
        public List<int> Discard = new List<int>();
        public int Turn, TurnsLeft = 1, Dir = 1;
        public string Phase = "play";
        public long TurnEnds;
        public int PendSeat = -1, PendCard = -1, PendLast = -1, PendCount;
        public bool PendCancelled;
        public long PendEnds;
        public int BombSeat = -1;
        public long BombEnds, PlaceEnds;
        public bool BombCan;
        public List<GEvent> Events = new List<GEvent>();
        public List<GChat> Chats = new List<GChat>();
        public int Seq;
        public bool Over, Dirty = true;
        public long OverAt, StartedAt, LastPush;
        public List<int[]> Results = new List<int[]>();
        public bool Practice;
        public int PendTarget = -1, GiveSeat = -1, GiveTo = -1;
        public long GiveEnds;
    }

    static class Program
    {
        const int MaxClients = 3000;
        const int MaxPerIp = 600;
        const int MaxLine = 1200;
        const long IdleMs = 70000;
        const long GraceMs = 8000;
        const long VoteMs = 3000;
        const int MinCoins = 100;
        static readonly string[] GemSkus = { "Jam1", "Jam2", "Jam3", "Jam4", "Jam5" };
        static readonly int[] GemAmounts = { 50, 115, 245, 500, 1150 };
        static string BazaarPackage = Environment.GetEnvironmentVariable("BAZAAR_PACKAGE") ?? "";
        static string BazaarSecret = Environment.GetEnvironmentVariable("BAZAAR_SECRET") ?? "";
        static string ServerSecret = "ge-1a58f2a2879e47e2f2d1506a023a4f6ade9ecc0801a09f8d";

        static readonly object G = new object();
        static readonly Dictionary<int, User> Users = new Dictionary<int, User>();
        static readonly Dictionary<int, Lobby> Lobbies = new Dictionary<int, Lobby>();
        static readonly ConcurrentDictionary<string, int> PerIp = new ConcurrentDictionary<string, int>();
        static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        static readonly Random Rng = new Random();
        static int total;
        static int nextLobby = 1;
        static bool listDirty;
        static long lastHeal;
        static int healTick;

        static string SupaUrl = "https://xhvyffbiafogekqxledq.supabase.co";
        static string SupaKey = "sb_publishable_zenVeKxuhtoy96iEN8l7wA_SBf3B3k5";

        static async Task Main(string[] args)
        {
            int port = 13264;
            var env = Environment.GetEnvironmentVariable("PORT");
            if (args.Length > 0) int.TryParse(args[0], out port);
            else if (!string.IsNullOrEmpty(env)) int.TryParse(env, out port);
            var u = Environment.GetEnvironmentVariable("SUPABASE_URL");
            var k = Environment.GetEnvironmentVariable("SUPABASE_KEY");
            if (!string.IsNullOrEmpty(u)) SupaUrl = u;
            if (!string.IsNullOrEmpty(k)) SupaKey = k;
            SupaUrl = SupaUrl.TrimEnd('/');

            var listener = new TcpListener(IPAddress.Any, port);
            listener.Start(512);
            Console.WriteLine("Realtime server listening on port " + port);

            try
            {
                VoiceUdp = new UdpClient(new IPEndPoint(IPAddress.Any, port));
                VoiceUdp.Client.ReceiveBufferSize = 1 << 20;
                VoiceUdp.Client.SendBufferSize = 1 << 20;
                _ = Task.Run(VoiceLoop);
                Console.WriteLine("Voice UDP listening on port " + port);
            }
            catch (Exception e) { Console.WriteLine("voice udp unavailable: " + e.Message); VoiceUdp = null; }

            _ = Task.Run(Pump);
            _ = Task.Run(Reaper);

            while (true)
            {
                TcpClient tcp;
                try { tcp = await listener.AcceptTcpClientAsync(); }
                catch (Exception e) { Console.WriteLine("accept: " + e.Message); await Task.Delay(200); continue; }
                _ = Task.Run(() => Handle(tcp));
            }
        }

        static async Task Reaper()
        {
            long lastLog = 0;
            while (true)
            {
                await Task.Delay(1000);
                try
                {
                    long now = Environment.TickCount64;
                    var verify = new List<User>();
                    lock (G)
                    {
                        foreach (var user in Users.Values.ToList())
                        {
                            if (user.IsBot) continue;
                            if (user.Conn == null && now >= user.DropAt && !InGame(user)) Drop(user);
                            else if (user.Conn != null && now - user.LastVerify > 30000) { user.LastVerify = now; verify.Add(user); }
                        }
                    }
                    foreach (var user in verify) _ = Task.Run(() => Reverify(user));
                    if (now - lastLog > 30000)
                    {
                        lastLog = now;
                        lock (G) Console.WriteLine(DateTime.Now.ToString("HH:mm:ss") + "  online=" + Volatile.Read(ref total) + "  users=" + Users.Count + "  lobbies=" + Lobbies.Count);
                    }
                }
                catch (Exception e) { Console.WriteLine("reaper: " + e.Message); }
            }
        }

        static async Task Reverify(User user)
        {
            var r = await Verify(user.Device, user.Token);
            lock (G)
            {
                if (r == null) return;
                if (r.Value.code != null)
                {
                    if (r.Value.code == "bad_session" || r.Value.code == "banned")
                    {
                        var c = user.Conn;
                        if (c != null) { c.Dead = true; c.Out.Writer.TryComplete(); }
                    }
                    return;
                }
                ApplyInfo(user, r.Value.root);
                if (user.Banned) KickBanned(user);
                MarkLobby(user.LobbyId);
            }
        }

        static void KickBanned(User user)
        {
            var conn = user.Conn;
            Game g;
            if (user.GameId != 0 && Games.TryGetValue(user.GameId, out g) && !g.Over)
            {
                int s = g.Seats.FindIndex(x => !x.Bot && x.Uid == user.Id);
                user.GameId = 0;
                if (s >= 0) Eliminate(g, s, Environment.TickCount64, false);
                if (conn != null) conn.Out.Writer.TryWrite("J {\"t\":\"gone\",\"why\":\"banned\"}");
                return;
            }
            if (user.LobbyId == 0) return;
            Lobby l;
            if (!Lobbies.TryGetValue(user.LobbyId, out l)) { user.LobbyId = 0; return; }
            if (l.Owner == user.Id)
            {
                Leave(user);
                if (conn != null) conn.Out.Writer.TryWrite("J {\"t\":\"gone\",\"why\":\"banned\"}");
            }
            else Kick(l, user, "banned");
        }

        static async Task Pump()
        {
            while (true)
            {
                await Task.Delay(25);
                try { Flush(); }
                catch (Exception e) { Console.WriteLine("pump: " + e.Message); }
            }
        }

        static void Flush()
        {
            lock (G)
            {
                long now = Environment.TickCount64;
                foreach (var user in Users.Values)
                {
                    if (user.AwayAt != 0 && user.LobbyId != 0 && now - user.AwayAt >= 3000 && now - user.AwayAt < 3100) MarkLobby(user.LobbyId);
                    if (user.Vote != 0 && now >= user.VoteUntil)
                    {
                        user.Vote = 0;
                        MarkLobby(user.LobbyId);
                    }
                }
                if (Games.Count > 0) GameTick(now);
                if (now - lastHeal > 3000)
                {
                    lastHeal = now;
                    healTick++;
                    foreach (var user in Users.Values)
                        if (user.Conn != null && (user.LobbyId != 0 || (user.Watch && healTick % 2 == 0))) user.Dirty = true;
                }
                if (listDirty)
                {
                    listDirty = false;
                    foreach (var user in Users.Values) if (user.Watch) user.Dirty = true;
                }
                string lobbiesJson = null;
                foreach (var user in Users.Values)
                {
                    if (!user.Dirty || user.Conn == null) continue;
                    user.Dirty = false;
                    if (lobbiesJson == null) lobbiesJson = LobbiesJson();
                    var text = new StringBuilder("J {\"t\":\"s\",\"hasL\":").Append(user.Watch ? "true" : "false");
                    if (user.Watch) text.Append(",\"lobbies\":").Append(lobbiesJson);
                    Lobby lobby;
                    if (user.LobbyId != 0 && Lobbies.TryGetValue(user.LobbyId, out lobby))
                        text.Append(",\"inRoom\":true,\"room\":").Append(LobbyJson(lobby));
                    else
                        text.Append(",\"inRoom\":false");
                    text.Append(",\"blocked\":[");
                    bool first = true;
                    foreach (var b in user.Blocked)
                    {
                        if (!first) text.Append(',');
                        first = false;
                        text.Append("{\"uid\":").Append(b.Key).Append(",\"name\":").Append(Q(b.Value)).Append('}');
                    }
                    text.Append("]}");
                    user.Conn.Out.Writer.TryWrite(text.ToString());
                }
            }
        }

        static string Q(string s)
        {
            return JsonSerializer.Serialize(s ?? "");
        }

        static string LobbiesJson()
        {
            var list = Lobbies.Values.Where(l => !l.InGame).OrderByDescending(l => l.Id).Take(60);
            var b = new StringBuilder("[");
            bool first = true;
            foreach (var l in list)
            {
                if (!first) b.Append(',');
                first = false;
                b.Append(LobbyJson(l));
            }
            return b.Append(']').ToString();
        }

        static string LobbyJson(Lobby l, bool withPass = false)
        {
            long now = Environment.TickCount64;
            User owner;
            Users.TryGetValue(l.Owner, out owner);
            var b = new StringBuilder("{\"id\":");
            b.Append(Q(l.Id.ToString())).Append(",\"name\":").Append(Q(l.Name)).Append(",\"code\":").Append(Q(l.Code))
             .Append(",\"locked\":").Append(l.Pass != "" ? "true" : "false").Append(withPass ? ",\"pass\":" + Q(l.Pass) : "").Append(",\"owner\":").Append(l.Owner)
             .Append(",\"ownerName\":").Append(Q(owner != null ? owner.Name : "")).Append(",\"players\":[");
            bool first = true;
            foreach (var id in l.Members)
            {
                User p;
                if (!Users.TryGetValue(id, out p)) continue;
                if (!first) b.Append(',');
                first = false;
                b.Append("{\"uid\":").Append(p.Id).Append(",\"code\":").Append(p.Code).Append(",\"name\":").Append(Q(p.Name))
                 .Append(",\"role\":").Append(Q(p.Role)).Append(",\"avatarVer\":").Append(p.AvatarVer)
                 .Append(",\"glow\":").Append(p.Glow ? "true" : "false")
                 .Append(",\"bot\":").Append(p.IsBot ? "true" : "false")
                 .Append(",\"away\":").Append(!p.IsBot && (p.Conn == null || (p.AwayAt != 0 && now - p.AwayAt >= 3000)) ? "true" : "false")
                 .Append(",\"ready\":").Append(p.Ready ? "true" : "false").Append(",\"mic\":").Append(p.Mic ? "true" : "false")
                 .Append(",\"vote\":").Append(p.Vote != 0 && now < p.VoteUntil ? p.Vote : 0).Append('}');
            }
            return b.Append("]}").ToString();
        }

        static void MarkLobby(int lobbyId)
        {
            listDirty = true;
            Lobby l;
            if (lobbyId == 0 || !Lobbies.TryGetValue(lobbyId, out l)) return;
            foreach (var id in l.Members)
            {
                User u;
                if (Users.TryGetValue(id, out u)) u.Dirty = true;
            }
        }

        static void Leave(User user)
        {
            if (user.LobbyId == 0) return;
            Lobby l;
            int id = user.LobbyId;
            user.LobbyId = 0;
            user.Ready = false;
            user.Mic = false;
            user.Vote = 0;
            user.Dirty = true;
            if (!Lobbies.TryGetValue(id, out l)) return;
            if (l.Owner == user.Id) { Close(l, "closed", user.Id); return; }
            l.Members.Remove(user.Id);
            MarkLobby(id);
        }

        static void Close(Lobby l, string why, int except)
        {
            Lobbies.Remove(l.Id);
            foreach (var id in l.Members)
            {
                User u;
                if (!Users.TryGetValue(id, out u)) continue;
                if (u.IsBot) { Users.Remove(id); continue; }
                u.LobbyId = 0;
                u.Ready = false;
                u.Mic = false;
                u.Vote = 0;
                u.Dirty = true;
                if (id != except && u.Conn != null) u.Conn.Out.Writer.TryWrite("J {\"t\":\"gone\",\"why\":" + Q(why) + "}");
            }
            listDirty = true;
        }

        static void Kick(Lobby l, User target, string why)
        {
            l.Members.Remove(target.Id);
            target.LobbyId = 0;
            target.Ready = false;
            target.Mic = false;
            target.Vote = 0;
            target.Dirty = true;
            if (target.Conn != null) target.Conn.Out.Writer.TryWrite("J {\"t\":\"gone\",\"why\":" + Q(why) + "}");
            MarkLobby(l.Id);
        }

        static void Drop(User user)
        {
            Leave(user);
            if (user.VoiceKey != 0) VoiceKeys.TryRemove(user.VoiceKey, out _);
            Users.Remove(user.Id);
            listDirty = true;
        }

        static bool ValidChannelChar(char ch)
        {
            return (ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9') || ch == '+' || ch == '/' || ch == '=';
        }

        static bool ValidPayload(string s)
        {
            if (s.Length < 4 || s.Length > 700) return false;
            foreach (var ch in s) if (!ValidChannelChar(ch)) return false;
            return true;
        }

        static UdpClient VoiceUdp;
        static readonly ConcurrentDictionary<long, User> VoiceKeys = new ConcurrentDictionary<long, User>();

        static async Task VoiceLoop()
        {
            while (true)
            {
                try
                {
                    var got = await VoiceUdp.ReceiveAsync();
                    var d = got.Buffer;
                    if (d.Length < 9) continue;
                    long key = BitConverter.ToInt64(d, 1);
                    User user;
                    if (!VoiceKeys.TryGetValue(key, out user)) continue;
                    long now = Environment.TickCount64;
                    if (d[0] == 1)
                    {
                        lock (G) { user.VoiceEp = got.RemoteEndPoint; user.VoiceSeen = now; }
                        VoiceUdp.Send(new byte[] { 1 }, 1, got.RemoteEndPoint);
                    }
                    else if (d[0] == 2 && d.Length > 9 && d.Length <= 900)
                    {
                        lock (G)
                        {
                            user.VoiceEp = got.RemoteEndPoint;
                            user.VoiceSeen = now;
                            user.VoiceTokens = Math.Min(80, user.VoiceTokens + (now - user.VoiceTime) / 1000.0 * 60);
                            user.VoiceTime = now;
                            if (user.VoiceTokens < 1) continue;
                            user.VoiceTokens -= 1;
                            var payload = new byte[d.Length - 9];
                            Buffer.BlockCopy(d, 9, payload, 0, payload.Length);
                            RelayVoiceBytes(user, payload);
                        }
                    }
                }
                catch (ObjectDisposedException) { return; }
                catch (Exception) { await Task.Delay(5); }
            }
        }

        static void RelayVoiceBytes(User me, byte[] payload)
        {
            Lobby l;
            if (!me.Mic || me.LobbyId == 0 || !Lobbies.TryGetValue(me.LobbyId, out l)) return;
            var packet = new byte[5 + payload.Length];
            packet[0] = 3;
            BitConverter.GetBytes(me.Id).CopyTo(packet, 1);
            Buffer.BlockCopy(payload, 0, packet, 5, payload.Length);
            string text = null;
            long now = Environment.TickCount64;
            foreach (var id in l.Members)
            {
                User u;
                if (id == me.Id || !Users.TryGetValue(id, out u)) continue;
                if (u.VoiceEp != null && now - u.VoiceSeen < 7000)
                {
                    try { VoiceUdp.Send(packet, packet.Length, u.VoiceEp); } catch (Exception) { }
                }
                else if (u.Conn != null)
                {
                    if (text == null) text = "V " + me.Id + " " + Convert.ToBase64String(payload);
                    if (u.Conn.Out.Reader.Count < 64) u.Conn.Out.Writer.TryWrite(text);
                }
            }
        }

        static bool AllowVoice(Conn c)
        {
            long now = Environment.TickCount64;
            c.VoiceTokens = Math.Min(150, c.VoiceTokens + (now - c.VoiceTime) / 1000.0 * 100);
            c.VoiceTime = now;
            if (c.VoiceTokens < 1) return false;
            c.VoiceTokens -= 1;
            return true;
        }

        static bool Allow(Conn c)
        {
            long now = Environment.TickCount64;
            c.Tokens = Math.Min(30, c.Tokens + (now - c.TokenTime) / 1000.0 * 12);
            c.TokenTime = now;
            if (c.Tokens < 1) return false;
            c.Tokens -= 1;
            return true;
        }

        static void RelayVoice(Conn from, string payload)
        {
            if (!ValidPayload(payload)) return;
            lock (G)
            {
                var me = from.User;
                Lobby l;
                if (me == null || me.Conn != from || !me.Mic || me.LobbyId == 0 || !Lobbies.TryGetValue(me.LobbyId, out l)) return;
                byte[] bytes;
                try { bytes = Convert.FromBase64String(payload); }
                catch (FormatException) { return; }
                RelayVoiceBytes(me, bytes);
            }
        }

        static async Task<(string code, JsonElement root)?> Verify(string device, string token)
        {
            try
            {
                var body = JsonSerializer.Serialize(new Dictionary<string, object> { { "p", new Dictionary<string, string> { { "action", "session" }, { "device", device }, { "token", token } } } });
                using var req = new HttpRequestMessage(HttpMethod.Post, SupaUrl + "/rest/v1/rpc/ge_api");
                req.Content = new StringContent(body, Encoding.UTF8, "application/json");
                req.Headers.Add("apikey", SupaKey);
                if (SupaKey.StartsWith("eyJ")) req.Headers.Add("Authorization", "Bearer " + SupaKey);
                var watch = System.Diagnostics.Stopwatch.StartNew();
                using var res = await Http.SendAsync(req);
                Console.WriteLine("verify: database answered in " + watch.ElapsedMilliseconds + " ms");
                if (!res.IsSuccessStatusCode)
                {
                    Console.WriteLine("verify: supabase answered " + (int)res.StatusCode + " " + (await res.Content.ReadAsStringAsync()));
                    return null;
                }
                var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                var root = doc.RootElement.Clone();
                if (root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True) return ((string)null, root);
                string code = root.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : "invalid";
                return (code, root);
            }
            catch (Exception e)
            {
                Console.WriteLine("verify: " + e.Message);
                return null;
            }
        }

        static async Task<string> PersistAsync(User user, string action, int target)
        {
            for (int i = 0; i < 3; i++)
            {
                try
                {
                    var body = JsonSerializer.Serialize(new Dictionary<string, object>
                    {
                        { "p", new Dictionary<string, string> { { "action", action }, { "device", user.Device }, { "token", user.Token }, { "target", target.ToString() } } }
                    });
                    using var req = new HttpRequestMessage(HttpMethod.Post, SupaUrl + "/rest/v1/rpc/ge_api");
                    req.Content = new StringContent(body, Encoding.UTF8, "application/json");
                    req.Headers.Add("apikey", SupaKey);
                    if (SupaKey.StartsWith("eyJ")) req.Headers.Add("Authorization", "Bearer " + SupaKey);
                    using var res = await Http.SendAsync(req);
                    if (res.IsSuccessStatusCode) return "ok";
                }
                catch (Exception) { }
                await Task.Delay(1500);
            }
            return "fail";
        }

        static void ApplyInfo(User u, JsonElement root)
        {
            u.Id = root.GetProperty("id").GetInt32();
            u.Code = root.TryGetProperty("userCode", out var c) ? c.GetInt32() : 0;
            u.Name = root.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
            u.Role = root.TryGetProperty("role", out var r) ? r.GetString() ?? "user" : "user";
            u.AvatarVer = root.TryGetProperty("avatarVer", out var a) ? a.GetInt32() : 0;
            u.Coins = root.TryGetProperty("coins", out var co) && co.ValueKind == JsonValueKind.Number ? co.GetInt32() : 0;
            u.Glow = root.TryGetProperty("glow", out var gl) && gl.ValueKind == JsonValueKind.True;
            u.Banned = root.TryGetProperty("playBan", out var pb) && pb.ValueKind == JsonValueKind.True;
            if (root.TryGetProperty("names", out var names) && names.ValueKind == JsonValueKind.Array)
            {
                int i = 0;
                foreach (var item in names.EnumerateArray())
                {
                    if (i > 3) break;
                    u.SlotName[i] = item.TryGetProperty("name", out var sn) ? sn.GetString() ?? "" : "";
                    u.SlotStatus[i] = item.TryGetProperty("status", out var ss) ? ss.GetString() ?? "" : "";
                    i++;
                }
            }
            if (root.TryGetProperty("blocked", out var blocked) && blocked.ValueKind == JsonValueKind.Array)
            {
                var fresh = new Dictionary<int, string>();
                foreach (var item in blocked.EnumerateArray())
                    fresh[item.GetProperty("uid").GetInt32()] = item.TryGetProperty("name", out var bn) ? bn.GetString() ?? "" : "";
                foreach (var pair in u.Blocked) if (!fresh.ContainsKey(pair.Key) && PendingBlock.Contains(u.Id + ":" + pair.Key)) fresh[pair.Key] = pair.Value;
                u.Blocked = fresh;
            }
            u.Dirty = true;
        }

        static readonly HashSet<string> PendingBlock = new HashSet<string>();

        static async Task Authenticate(Conn c, string device, string token)
        {
            User cached = null;
            if (device.Length < 4 || device.Length > 100 || token.Length < 8 || token.Length > 200) { c.Dead = true; c.Out.Writer.TryComplete(); return; }
            (string code, JsonElement root)? r = null;
            lock (G)
            {
                foreach (var known in Users.Values)
                    if (known.Token == token && known.Device == device && Environment.TickCount64 - known.LastVerify < 1800000) { cached = known; break; }
            }
            if (cached == null)
            {
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    r = await Verify(device, token);
                    if (r != null) break;
                    await Task.Delay(400);
                }
            }
            else if (Environment.TickCount64 - cached.LastVerify > 60000)
            {
                var stale = cached;
                stale.LastVerify = Environment.TickCount64 - 30000;
                _ = Task.Run(async () =>
                {
                    var check = await Verify(device, token);
                    if (check == null) return;
                    lock (G)
                    {
                        if (check.Value.code == null) { ApplyInfo(stale, check.Value.root); stale.LastVerify = Environment.TickCount64; }
                        else if (check.Value.code == "bad_session" && stale.Conn != null) { stale.Conn.Dead = true; stale.Conn.Out.Writer.TryComplete(); stale.LastVerify = 0; }
                    }
                });
            }
            if (cached == null && (r == null || r.Value.code != null))
            {
                Console.WriteLine("auth failed: " + (r == null ? "no answer from supabase" : r.Value.code));
                c.Out.Writer.TryWrite("J {\"t\":\"auth\",\"ok\":false,\"code\":" + Q(r == null ? "try_again" : r.Value.code) + "}");
                await Task.Delay(300);
                c.Dead = true;
                c.Out.Writer.TryComplete();
                return;
            }
            lock (G)
            {
                if (c.Dead) return;
                int id = cached != null ? cached.Id : r.Value.root.GetProperty("id").GetInt32();
                User user;
                if (!Users.TryGetValue(id, out user))
                {
                    user = new User();
                    Users[id] = user;
                }
                else if (user.Conn != null && user.Conn != c)
                {
                    var old = user.Conn;
                    old.User = null;
                    old.Dead = true;
                    old.Out.Writer.TryComplete();
                }
                if (cached == null) ApplyInfo(user, r.Value.root);
                user.Device = device;
                user.Token = token;
                user.Conn = c;
                Game back;
                if (user.GameId != 0 && Games.TryGetValue(user.GameId, out back)) back.Dirty = true;
                user.DropAt = 0;
                user.AwayAt = 0;
                if (cached == null) user.LastVerify = Environment.TickCount64;
                c.User = user;
                user.Dirty = true;
                MarkLobby(user.LobbyId);
                Console.WriteLine("auth ok: user " + id);
                if (user.VoiceKey != 0) VoiceKeys.TryRemove(user.VoiceKey, out _);
                user.VoiceKey = BitConverter.ToInt64(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8), 0);
                if (user.VoiceKey == 0) user.VoiceKey = 1;
                user.VoiceEp = null;
                VoiceKeys[user.VoiceKey] = user;
                c.Out.Writer.TryWrite("J {\"t\":\"auth\",\"ok\":true" + (VoiceUdp != null ? ",\"vk\":\"" + user.VoiceKey + "\"" : "") + "}");
            }
        }

        static string Res(int n, bool ok, string code, string extra = "")
        {
            return "J {\"t\":\"res\",\"n\":" + n + ",\"ok\":" + (ok ? "true" : "false") + ",\"code\":" + Q(code ?? "") + extra + "}";
        }

        static async Task Command(Conn c, string line)
        {
            JsonDocument doc;
            try { doc = JsonDocument.Parse(line.Substring(2)); }
            catch (Exception) { return; }
            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return;
                string type = Str(root, "t");
                if (type == "auth")
                {
                    if (Interlocked.Exchange(ref c.Authing, 1) == 1) return;
                    try { await Authenticate(c, Str(root, "device"), Str(root, "token")); }
                    catch (Exception e) { Console.WriteLine("auth error: " + e); }
                    finally { Interlocked.Exchange(ref c.Authing, 0); }
                    return;
                }
                var me = c.User;
                if (me == null) return;
                if (type == "watch")
                {
                    lock (G)
                    {
                        bool on = root.TryGetProperty("on", out var o) && o.ValueKind == JsonValueKind.True;
                        me.Watch = on;
                        me.Dirty = true;
                    }
                    return;
                }
                if (type == "away")
                {
                    lock (G)
                    {
                        bool on = root.TryGetProperty("on", out var o2) && o2.ValueKind == JsonValueKind.True;
                        me.AwayAt = on ? Environment.TickCount64 : 0;
                        if (on) me.Mic = false;
                        MarkLobby(me.LobbyId);
                    }
                    return;
                }
                if (type != "act") return;
                int n = root.TryGetProperty("n", out var nn) && nn.ValueKind == JsonValueKind.Number ? nn.GetInt32() : 0;
                string action = Str(root, "a");

                if (action == "buy")
                {
                    var answer = await Buy(me, Str(root, "sku"), Str(root, "purchase"), Str(root, "package"));
                    c.Out.Writer.TryWrite(Res(n, answer == "ok", answer == "ok" ? "" : answer));
                    return;
                }

                if (action == "start")
                {
                    Lobby startLobby;
                    List<User> startHumans;
                    string startError;
                    lock (G) startError = StartPrepare(me, out startLobby, out startHumans);
                    if (startError != null)
                    {
                        c.Out.Writer.TryWrite(Res(n, startError == "starting", startError == "starting" ? "" : startError));
                        return;
                    }
                    bool practice = false;
                    string staked = "ok";
                    try { staked = await TakeStake(startHumans); }
                    catch (Exception stakeFailure) { Console.WriteLine("stake error: " + stakeFailure); staked = "try_again"; }
                    lock (G)
                    {
                        startLobby.Starting = false;
                        bool same = Lobbies.ContainsKey(startLobby.Id) && startLobby.Members.Count == 4 && startHumans.All(u => u.LobbyId == startLobby.Id && u.Conn != null);
                        if (staked == "ok" && !same && !practice)
                        {
                            _ = Task.Run(() => SettleWithRetry(startHumans.Select(u => new int[] { u.Id, Stake, 0, 0, 0, 0 }).ToList(), false));
                            staked = "try_again";
                        }
                        if (staked != "ok")
                        {
                            c.Out.Writer.TryWrite(Res(n, false, staked));
                            return;
                        }
                        if (!Lobbies.ContainsKey(startLobby.Id) || startLobby.Members.Count != 4 || startLobby.InGame)
                        {
                            c.Out.Writer.TryWrite(Res(n, false, "invalid"));
                            return;
                        }
                        StartGame(startLobby, practice);
                        c.Out.Writer.TryWrite(Res(n, true, ""));
                    }
                    return;
                }

                if (action == "create")
                {
                    int wantSlot = Num(root, "slot");
                    bool slotOk;
                    lock (G) slotOk = wantSlot >= 0 && wantSlot <= 3 && me.SlotStatus[wantSlot] == "active" && me.SlotName[wantSlot] != "";
                    if (!slotOk)
                    {
                        var fresh = await Verify(me.Device, me.Token);
                        if (fresh != null && fresh.Value.code == null) lock (G) { ApplyInfo(me, fresh.Value.root); me.LastVerify = Environment.TickCount64; }
                    }
                }

                if ((action == "create" || action == "join") && Environment.TickCount64 - me.LastVerify > 20000)
                {
                    me.LastVerify = Environment.TickCount64;
                    var refreshUser = me;
                    _ = Task.Run(async () =>
                    {
                        var r = await Verify(refreshUser.Device, refreshUser.Token);
                        if (r != null && r.Value.code == null) lock (G) { ApplyInfo(refreshUser, r.Value.root); refreshUser.LastVerify = Environment.TickCount64; }
                    });
                }

                if (me.Banned && (action == "create" || action == "join" || action == "start" || action == "ready"))
                {
                    lock (G) KickBanned(me);
                    c.Out.Writer.TryWrite(Res(n, false, "banned"));
                    return;
                }

                string reply;
                lock (G)
                {
                    reply = Act(me, n, action, root);
                    if (action == "create") Console.WriteLine("create by " + me.Id + ": " + reply.Substring(0, Math.Min(100, reply.Length)));
                    if (!reply.StartsWith("PERSIST:")) c.Out.Writer.TryWrite(reply);
                    else c.Out.Writer.TryWrite(Res(n, true, ""));
                }
                if (reply.StartsWith("PERSIST:"))
                {
                    var parts = reply.Split(':');
                    int target = int.Parse(parts[2]);
                    string persistAction = parts[1];
                    _ = Task.Run(async () =>
                    {
                        await PersistAsync(me, persistAction, target);
                        lock (G) PendingBlock.Remove(me.Id + ":" + target);
                    });
                }
            }
        }

        static async Task<string> Buy(User me, string sku, string purchase, string clientPackage)
        {
            int index = Array.IndexOf(GemSkus, sku);
            if (index < 0 || purchase.Length < 4 || purchase.Length > 300) return "invalid";
            string package = BazaarPackage != "" ? BazaarPackage : clientPackage;
            if (package.Length < 3 || package.Length > 100) package = "";
            if (package == "") { Console.WriteLine("buy: BAZAAR_PACKAGE is empty"); return "no_package"; }
            if (BazaarSecret == "") { Console.WriteLine("buy: BAZAAR_SECRET is empty"); return "no_bazaar_secret"; }
            if (ServerSecret == "") { Console.WriteLine("buy: GE_SERVER_SECRET is empty"); return "no_secret"; }
            try
            {
                var url = "https://pardakht.cafebazaar.ir/devapi/v2/api/validate/" + Uri.EscapeDataString(package) + "/inapp/" + Uri.EscapeDataString(sku) + "/purchases/" + Uri.EscapeDataString(purchase) + "/";
                using var check = new HttpRequestMessage(HttpMethod.Get, url);
                check.Headers.Add("CAFEBAZAAR-PISHKHAN-API-SECRET", BazaarSecret);
                using var answer = await Http.SendAsync(check);
                var answerText = await answer.Content.ReadAsStringAsync();
                if (!answer.IsSuccessStatusCode)
                {
                    Console.WriteLine("buy: bazaar http " + (int)answer.StatusCode + " " + answerText);
                    return (int)answer.StatusCode == 401 || (int)answer.StatusCode == 403 ? "no_bazaar_secret" : "invalid";
                }
                var doc = JsonDocument.Parse(answerText);
                if (doc.RootElement.TryGetProperty("purchaseState", out var state) && state.ValueKind == JsonValueKind.Number && state.GetInt32() != 0) return "invalid";

                var body = JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    { "p", new Dictionary<string, string> {
                        { "action", "srv_grant" }, { "secret", ServerSecret }, { "user", me.Id.ToString() },
                        { "gems", GemAmounts[index].ToString() }, { "purchase", purchase }, { "sku", sku } } }
                });
                using var grant = new HttpRequestMessage(HttpMethod.Post, SupaUrl + "/rest/v1/rpc/ge_api");
                grant.Content = new StringContent(body, Encoding.UTF8, "application/json");
                grant.Headers.Add("apikey", SupaKey);
                if (SupaKey.StartsWith("eyJ")) grant.Headers.Add("Authorization", "Bearer " + SupaKey);
                using var done = await Http.SendAsync(grant);
                var doneText = await done.Content.ReadAsStringAsync();
                if (!done.IsSuccessStatusCode) { Console.WriteLine("buy: grant http " + (int)done.StatusCode + " " + doneText); return "try_again"; }
                var result = JsonDocument.Parse(doneText);
                if (result.RootElement.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True) return "ok";
                Console.WriteLine("buy: grant refused " + doneText);
                return result.RootElement.TryGetProperty("code", out var gc) && gc.ValueKind == JsonValueKind.String && gc.GetString() == "denied" ? "bad_secret" : "try_again";
            }
            catch (Exception e)
            {
                Console.WriteLine("buy: " + e.Message);
                return "try_again";
            }
        }

        static string Str(JsonElement root, string name)
        {
            if (root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String) return v.GetString() ?? "";
            return "";
        }

        static int Num(JsonElement root, string name)
        {
            var s = Str(root, name);
            int v;
            return int.TryParse(s, out v) ? v : 0;
        }

        static string Act(User me, int n, string a, JsonElement p)
        {
            Lobby lobby = null;
            if (me.LobbyId != 0) Lobbies.TryGetValue(me.LobbyId, out lobby);
            bool owns = lobby != null && lobby.Owner == me.Id;
            long now = Environment.TickCount64;

            switch (a)
            {
                case "create":
                {
                    int slot = Num(p, "slot");
                    string pass = Str(p, "lobby_password");
                    if (slot < 0 || slot > 3) return Res(n, false, "invalid");
                    if (InGame(me)) return Res(n, false, "in_game");
                    if (me.SlotStatus[slot] != "active" || me.SlotName[slot] == "") return Res(n, false, "need_name");
                    if (pass != "" && (pass.Length < 2 || pass.Length > 10)) return Res(n, false, "invalid");
                    if (me.Coins < MinCoins) return Res(n, false, "no_coins");
                    if (Lobbies.Count > 400) return Res(n, false, "try_again");
                    Leave(me);
                    var l = new Lobby { Id = nextLobby++, Name = me.SlotName[slot], Pass = pass, Owner = me.Id, Code = "#L" + Rng.Next(1000, 10000) };
                    l.Members.Add(me.Id);
                    Lobbies[l.Id] = l;
                    me.LobbyId = l.Id;
                    me.Ready = false; me.Mic = false; me.Vote = 0;
                    MarkLobby(l.Id);
                    return Res(n, true, "");
                }
                case "join":
                {
                    int id = Num(p, "lobby");
                    Lobby target;
                    if (!Lobbies.TryGetValue(id, out target)) return Res(n, false, "no_lobby");
                    if (me.LobbyId == target.Id) return Res(n, true, "");
                    if (InGame(me)) return Res(n, false, "in_game");
                    if (target.InGame) return Res(n, false, "started");
                    if (me.Coins < MinCoins) return Res(n, false, "no_coins");
                    User owner;
                    if (target.Banned.Contains(me.Id)) return Res(n, false, "blocked");
                    if (Users.TryGetValue(target.Owner, out owner) && owner.Blocked.ContainsKey(me.Id)) return Res(n, false, "blocked");
                    if (target.Pass != "")
                    {
                        if (now - me.JoinFailTime > 60000) me.JoinFails = 0;
                        if (me.JoinFails >= 8) return Res(n, false, "too_many");
                        if (target.Pass != Str(p, "lobby_password"))
                        {
                            me.JoinFails++;
                            me.JoinFailTime = now;
                            return Res(n, false, "wrong_password");
                        }
                    }
                    if (target.Members.Count >= 4) return Res(n, false, "full");
                    Leave(me);
                    target.Members.Add(me.Id);
                    me.LobbyId = target.Id;
                    me.Ready = false; me.Mic = false; me.Vote = 0;
                    MarkLobby(target.Id);
                    return Res(n, true, "");
                }
                case "leave":
                    if (InGame(me)) return Res(n, false, "in_game");
                    Leave(me);
                    return Res(n, true, "");
                case "bot_add":
                    return BotAdd(me, n, lobby);
                case "bot_remove":
                    return BotRemove(me, n, lobby, Num(p, "target"));
                case "g_draw":
                case "g_play":
                case "g_nope":
                case "g_give":
                case "g_defuse":
                case "g_place":
                case "g_chat":
                case "g_leave":
                case "g_exit":
                    return GameAct(me, n, a, p);
                case "ready":
                    if (lobby == null) return Res(n, false, "no_lobby");
                    { string wanted = Str(p, "value"); me.Ready = wanted == "" ? !me.Ready : wanted == "1"; }
                    MarkLobby(lobby.Id);
                    return Res(n, true, "");
                case "mic":
                    if (lobby == null) return Res(n, false, "no_lobby");
                    { string wanted = Str(p, "value"); me.Mic = wanted == "" ? !me.Mic : wanted == "1"; }
                    MarkLobby(lobby.Id);
                    return Res(n, true, "");
                case "vote":
                {
                    if (lobby == null) return Res(n, false, "no_lobby");
                    int v = Str(p, "value") == "1" ? 1 : -1;
                    if (me.Vote == v && now < me.VoteUntil) me.Vote = 0;
                    else me.Vote = v;
                    me.VoteUntil = now + VoteMs;
                    MarkLobby(lobby.Id);
                    return Res(n, true, "");
                }
                case "kick":
                case "transfer":
                case "block":
                {
                    if (!owns) return Res(n, false, "denied");
                    int tid = Num(p, "target");
                    User target;
                    if (tid == me.Id || !Users.TryGetValue(tid, out target) || target.LobbyId != lobby.Id) return Res(n, false, "invalid");
                    if (a == "transfer")
                    {
                        lobby.Owner = target.Id;
                        lobby.Members.Remove(target.Id);
                        lobby.Members.Insert(0, target.Id);
                        MarkLobby(lobby.Id);
                        return Res(n, true, "");
                    }
                    if (a == "block")
                    {
                        lobby.Banned.Add(target.Id);
                        Kick(lobby, target, "kicked");
                        return Res(n, true, "");
                    }
                    Kick(lobby, target, "kicked");
                    return Res(n, true, "");
                }
                case "unblock":
                {
                    int tid = Num(p, "target");
                    if (!me.Blocked.Remove(tid)) return Res(n, false, "invalid");
                    me.Dirty = true;
                    PendingBlock.Remove(me.Id + ":" + tid);
                    return "PERSIST:unblock:" + tid;
                }
                case "lobby_inspect":
                case "lobby_delete":
                {
                    if (me.Role != "admin" && me.Role != "creator") return Res(n, false, "denied");
                    Lobby target;
                    if (!Lobbies.TryGetValue(Num(p, "lobby"), out target)) return Res(n, false, "no_lobby");
                    if (a == "lobby_inspect") return Res(n, true, "", ",\"inspected\":" + LobbyJson(target, true));
                    bool self = target.Id == me.LobbyId;
                    Close(target, "closed", self ? me.Id : 0);
                    return Res(n, true, "");
                }
            }
            return Res(n, false, "invalid");
        }

        const int TDefuse = 0, TBomb = 1, TAttack = 2, TSkip = 3, TShuffle = 4, TFuture = 5, TNope = 6, TBottom = 7, TReverse = 8, TFavor = 9;
        const long TurnMs = 30000, NopeMs = 3500, BombMs = 20000, BombNoDefuseMs = 2800, PlaceMs = 30000, GiveMs = 30000, FutureMs = 9000, OverKeepMs = 90000;
        const int StartDefuse = 1, StartCards = 4, DefuseTotal = 6, DeckOthers = 18, Stake = 100, MaxStrikes = 3;
        static readonly int[] PoolCounts = { 0, 0, 7, 8, 6, 8, 8, 6, 6, 5 };
        static readonly int[] Payout = { 150, 130, 0, 0 };
        static readonly int[] PointsFor = { 13, 11, -5, -10 };
        static readonly Dictionary<int, Game> Games = new Dictionary<int, Game>();
        static int nextGame = 1;
        static int nextBot = -1;

        static bool InGame(User user)
        {
            Game g;
            return user.GameId != 0 && Games.TryGetValue(user.GameId, out g) && !g.Over;
        }

        static void Shuffle(List<int> list)
        {
            for (int i = list.Count - 1; i > 0; i--)
            {
                int j = Rng.Next(i + 1);
                int t = list[i];
                list[i] = list[j];
                list[j] = t;
            }
        }

        static void AddEvent(Game g, string k, int s, int c, int x)
        {
            g.Seq++;
            g.Events.Add(new GEvent { Seq = g.Seq, K = k, S = s, C = c, X = x });
            if (g.Events.Count > 16) g.Events.RemoveAt(0);
            g.Dirty = true;
        }

        static void ClearPeeks(Game g)
        {
            foreach (var seat in g.Seats) seat.Peek = null;
        }

        static int NextAlive(Game g, int from)
        {
            int n = g.Seats.Count;
            int i = from;
            for (int k = 0; k < n; k++)
            {
                i = ((i + g.Dir) % n + n) % n;
                if (g.Seats[i].Alive) return i;
            }
            return from;
        }

        static void BeginTurn(Game g, long now)
        {
            g.Phase = "play";
            g.TurnEnds = now + TurnMs;
            var seat = g.Seats[g.Turn];
            if (seat.Bot) seat.BotAt = now + Rng.Next(1500, 3200);
            g.Dirty = true;
        }

        static void StartTurnFor(Game g, int s, int turns, long now)
        {
            g.Turn = s;
            g.TurnsLeft = turns;
            g.Seats[s].BotPlays = 0;
            BeginTurn(g, now);
        }

        static void ConsumeTurn(Game g, long now)
        {
            g.TurnsLeft--;
            if (g.TurnsLeft > 0) BeginTurn(g, now);
            else StartTurnFor(g, NextAlive(g, g.Turn), 1, now);
        }

        static void RefillDeck(Game g)
        {
            g.Deck.AddRange(g.Discard);
            g.Discard.Clear();
            Shuffle(g.Deck);
        }

        static void StartGame(Lobby l, bool practice)
        {
            long now = Environment.TickCount64;
            var g = new Game { Id = nextGame++, LobbyId = l.Id, StartedAt = now, LastPush = now, Practice = practice };
            foreach (var id in l.Members)
            {
                User u = Users[id];
                g.Seats.Add(new Seat { Uid = u.Id, Bot = u.IsBot, Name = u.Name, Role = u.Role, AvatarVer = u.AvatarVer, Glow = u.Glow });
            }
            var pool = new List<int>();
            for (int type = 2; type <= 9; type++)
                for (int k = 0; k < PoolCounts[type]; k++) pool.Add(type);
            Shuffle(pool);
            foreach (var seat in g.Seats)
            {
                for (int k = 0; k < StartDefuse; k++) seat.Hand.Add(TDefuse);
                for (int k = 0; k < StartCards; k++)
                {
                    seat.Hand.Add(pool[pool.Count - 1]);
                    pool.RemoveAt(pool.Count - 1);
                }
            }
            if (pool.Count > DeckOthers) pool.RemoveRange(DeckOthers, pool.Count - DeckOthers);
            for (int k = 0; k < DefuseTotal - StartDefuse * g.Seats.Count; k++) pool.Add(TDefuse);
            for (int k = 0; k < g.Seats.Count - 1; k++) pool.Add(TBomb);
            Shuffle(pool);
            g.Deck = pool;
            Games[g.Id] = g;
            l.InGame = true;
            foreach (var id in l.Members)
            {
                User u = Users[id];
                u.GameId = u.IsBot ? 0 : g.Id;
                u.Ready = false;
                u.Mic = false;
                u.Vote = 0;
                u.Dirty = true;
            }
            AddEvent(g, "start", -1, -1, 0);
            StartTurnFor(g, Rng.Next(g.Seats.Count), 1, now);
            listDirty = true;
            MarkLobby(l.Id);
        }

        static string StartPrepare(User me, out Lobby lobby, out List<User> humans)
        {
            humans = new List<User>();
            lobby = null;
            if (me.LobbyId == 0 || !Lobbies.TryGetValue(me.LobbyId, out lobby)) return "no_lobby";
            if (lobby.Owner != me.Id) return "denied";
            if (lobby.Starting && Environment.TickCount64 - lobby.StartingAt > 15000) lobby.Starting = false;
            if (lobby.Starting) return "starting";
            if (lobby.InGame) return "invalid";
            if (lobby.Members.Count < 4) return "need_four";
            foreach (var id in lobby.Members)
            {
                User u;
                if (!Users.TryGetValue(id, out u)) return "invalid";
                if (!u.IsBot && id != me.Id && !u.Ready) return "need_ready";
                if (!u.IsBot)
                {
                    if (u.GameId != 0 && InGame(u)) return "in_game";
                    if (u.Coins < Stake) return "member_coins";
                    humans.Add(u);
                }
            }
            lobby.Starting = true;
            lobby.StartingAt = Environment.TickCount64;
            return null;
        }

        static string Eliminate(Game g, int s, long now, bool byBomb)
        {
            var seat = g.Seats[s];
            if (!seat.Alive) return "ok";
            seat.Alive = false;
            int alive = g.Seats.Count(x => x.Alive);
            seat.Place = alive + 1;
            g.Discard.AddRange(seat.Hand);
            seat.Hand.Clear();
            seat.Peek = null;
            AddEvent(g, "explode", s, TBomb, byBomb ? 0 : 1);
            bool wasTurn = g.Turn == s;
            if (g.Phase == "nope" && g.PendSeat == s) { g.PendSeat = -1; g.PendCard = -1; g.PendCount = 0; g.PendCancelled = false; g.Phase = "play"; }
            if (g.BombSeat == s) g.BombSeat = -1;
            if (alive <= 1) { FinishGame(g, now); return "ok"; }
            if (wasTurn)
            {
                g.PendSeat = -1;
                g.PendCard = -1;
                g.BombSeat = -1;
                StartTurnFor(g, NextAlive(g, s), 1, now);
            }
            g.Dirty = true;
            return "ok";
        }

        static void FinishGame(Game g, long now)
        {
            for (int i = 0; i < g.Seats.Count; i++)
                if (g.Seats[i].Alive) g.Seats[i].Place = 1;
            g.Over = true;
            g.OverAt = now;
            g.Phase = "over";
            g.PendSeat = -1;
            g.BombSeat = -1;
            int minutes = (int)Math.Max(0, (now - g.StartedAt) / 60000);
            var items = new List<int[]>();
            for (int i = 0; i < g.Seats.Count; i++)
            {
                var seat = g.Seats[i];
                int place = Math.Max(1, Math.Min(4, seat.Place));
                g.Results.Add(new int[] { i, place, g.Practice ? Stake : Payout[place - 1], g.Practice ? 0 : PointsFor[place - 1] });
                if (!seat.Bot && !g.Practice) items.Add(new int[] { seat.Uid, Payout[place - 1], PointsFor[place - 1], place == 1 ? 1 : 0, 1, minutes });
            }
            AddEvent(g, "over", -1, -1, 0);
            if (items.Count > 0) _ = Task.Run(() => SettleWithRetry(items, false));
            Lobby l;
            if (Lobbies.TryGetValue(g.LobbyId, out l)) Close(l, "closed", 0);
            foreach (var seat in g.Seats)
            {
                User u;
                if (!seat.Bot && Users.TryGetValue(seat.Uid, out u) && u.Conn == null) u.GameId = 0;
            }
        }

        static void DrawCard(Game g, int s, bool bottom, long now)
        {
            var seat = g.Seats[s];
            if (g.Deck.Count == 0) RefillDeck(g);
            if (g.Deck.Count == 0) { ConsumeTurn(g, now); return; }
            int idx = bottom ? g.Deck.Count - 1 : 0;
            int c = g.Deck[idx];
            g.Deck.RemoveAt(idx);
            ClearPeeks(g);
            if (c == TBomb)
            {
                AddEvent(g, "bomb", s, TBomb, 0);
                g.Phase = "bomb";
                g.BombSeat = s;
                g.BombCan = seat.Hand.Contains(TDefuse);
                g.BombEnds = now + (g.BombCan ? BombMs : BombNoDefuseMs);
                if (seat.Bot) seat.BotAt = now + Rng.Next(1200, 2600);
                g.Dirty = true;
                return;
            }
            seat.Hand.Add(c);
            AddEvent(g, bottom ? "drawb" : "draw", s, c, 0);
            ConsumeTurn(g, now);
        }

        static void PlanBotNopes(Game g, long now)
        {
            for (int i = 0; i < g.Seats.Count; i++)
            {
                var seat = g.Seats[i];
                seat.BotNopeAt = 0;
                if (!seat.Bot || !seat.Alive || i == g.PendLast || !seat.Hand.Contains(TNope)) continue;
                if (Rng.Next(100) < 28) seat.BotNopeAt = now + Rng.Next(700, 2400);
            }
        }

        static string PlayCard(Game g, int s, int card, long now, int target = -1)
        {
            var seat = g.Seats[s];
            if (g.Over || !seat.Alive) return "invalid";
            if (g.Phase != "play" || g.Turn != s) return "not_turn";
            if (card != TAttack && card != TSkip && card != TShuffle && card != TFuture && card != TBottom && card != TReverse && card != TFavor) return "bad_card";
            if (card == TFavor && (target < 0 || target >= g.Seats.Count || target == s || !g.Seats[target].Alive || g.Seats[target].Hand.Count == 0)) return "bad_target";
            if (!seat.Hand.Remove(card)) return "no_card";
            seat.Strikes = 0;
            g.Discard.Add(card);
            AddEvent(g, "play", s, card, card == TFavor ? target : 0);
            g.PendTarget = card == TFavor ? target : -1;
            g.Phase = "nope";
            g.PendSeat = s;
            g.PendCard = card;
            g.PendLast = s;
            g.PendCount = 0;
            g.PendCancelled = false;
            g.PendEnds = now + NopeMs;
            g.TurnEnds += NopeMs;
            PlanBotNopes(g, now);
            g.Dirty = true;
            return "ok";
        }

        static string PlayNope(Game g, int s, long now)
        {
            var seat = g.Seats[s];
            if (g.Over || !seat.Alive) return "invalid";
            if (g.Phase != "nope" || s == g.PendLast) return "not_now";
            if (!seat.Hand.Remove(TNope)) return "no_card";
            seat.Strikes = 0;
            g.Discard.Add(TNope);
            AddEvent(g, "nope", s, TNope, 0);
            g.PendCancelled = !g.PendCancelled;
            g.PendLast = s;
            g.PendCount++;
            g.PendEnds = now + NopeMs;
            g.TurnEnds += NopeMs;
            PlanBotNopes(g, now);
            g.Dirty = true;
            return "ok";
        }

        static void ResolvePending(Game g, long now)
        {
            int s = g.PendSeat, card = g.PendCard;
            bool cancelled = g.PendCancelled;
            g.PendSeat = -1;
            g.PendCard = -1;
            g.PendCount = 0;
            g.PendCancelled = false;
            g.Phase = "play";
            g.Dirty = true;
            if (s < 0 || !g.Seats[s].Alive) return;
            if (cancelled)
            {
                AddEvent(g, "cancel", s, card, 0);
                if (g.Seats[s].Bot) g.Seats[s].BotAt = now + Rng.Next(1200, 2400);
                return;
            }
            var seat = g.Seats[s];
            if (seat.Bot) seat.BotAt = now + Rng.Next(1200, 2400);
            switch (card)
            {
                case TSkip:
                    AddEvent(g, "skip", s, card, 0);
                    ConsumeTurn(g, now);
                    break;
                case TAttack:
                    AddEvent(g, "attack", s, card, 0);
                    StartTurnFor(g, NextAlive(g, g.Turn), 2, now);
                    break;
                case TReverse:
                    g.Dir = -g.Dir;
                    AddEvent(g, "reverse", s, card, g.Dir);
                    ConsumeTurn(g, now);
                    break;
                case TShuffle:
                    Shuffle(g.Deck);
                    ClearPeeks(g);
                    AddEvent(g, "shuffle", s, card, 0);
                    break;
                case TFuture:
                    {
                        int n = Math.Min(3, g.Deck.Count);
                        var top = new int[n];
                        for (int i = 0; i < n; i++) top[i] = g.Deck[i];
                        seat.Peek = top;
                        seat.PeekEnds = now + FutureMs;
                        AddEvent(g, "future", s, card, 0);
                    }
                    break;
                case TBottom:
                    AddEvent(g, "bottom", s, card, 0);
                    DrawCard(g, s, true, now);
                    break;
                case TFavor:
                    {
                        int giver = g.PendTarget;
                        g.PendTarget = -1;
                        if (giver < 0 || giver >= g.Seats.Count || !g.Seats[giver].Alive || g.Seats[giver].Hand.Count == 0)
                        {
                            AddEvent(g, "cancel", s, card, 0);
                            break;
                        }
                        AddEvent(g, "favor", s, card, giver);
                        g.Phase = "give";
                        g.GiveSeat = giver;
                        g.GiveTo = s;
                        g.GiveEnds = now + GiveMs;
                        g.TurnEnds += GiveMs;
                        if (g.Seats[giver].Bot) g.Seats[giver].BotAt = now + Rng.Next(1200, 2400);
                    }
                    break;
            }
        }

        static string GiveCard(Game g, int s, int card, long now)
        {
            if (g.Over) return "invalid";
            if (g.Phase != "give" || g.GiveSeat != s) return "not_now";
            var giver = g.Seats[s];
            if (giver.Hand.Count == 0) return "no_card";
            if (card < 0 || !giver.Hand.Contains(card)) card = giver.Hand[Rng.Next(giver.Hand.Count)];
            giver.Hand.Remove(card);
            int to = g.GiveTo;
            if (to >= 0 && to < g.Seats.Count && g.Seats[to].Alive) g.Seats[to].Hand.Add(card);
            else g.Discard.Add(card);
            giver.Strikes = 0;
            g.Phase = "play";
            g.GiveSeat = -1;
            g.GiveTo = -1;
            AddEvent(g, "give", s, card, to);
            if (to >= 0 && to < g.Seats.Count && g.Seats[to].Bot) g.Seats[to].BotAt = now + Rng.Next(1200, 2400);
            g.Dirty = true;
            return "ok";
        }

        static int BotGiveChoice(Seat seat)
        {
            var options = seat.Hand.Where(x => x != TDefuse).ToList();
            if (options.Count == 0) options = seat.Hand.ToList();
            return options.Count == 0 ? -1 : options[Rng.Next(options.Count)];
        }

        static string DoDefuse(Game g, int s, long now)
        {
            var seat = g.Seats[s];
            if (g.Over || !seat.Alive) return "invalid";
            if (g.Phase != "bomb" || g.BombSeat != s) return "not_now";
            if (!seat.Hand.Remove(TDefuse)) return "no_card";
            seat.Strikes = 0;
            g.Discard.Add(TDefuse);
            AddEvent(g, "defuse", s, TDefuse, 0);
            g.Phase = "place";
            g.PlaceEnds = now + PlaceMs;
            if (seat.Bot) seat.BotAt = now + Rng.Next(1300, 2600);
            g.Dirty = true;
            return "ok";
        }

        static string PlaceBomb(Game g, int s, int pos, long now)
        {
            var seat = g.Seats[s];
            if (g.Over || !seat.Alive) return "invalid";
            if (g.Phase != "place" || g.BombSeat != s) return "not_now";
            pos = Math.Max(0, Math.Min(g.Deck.Count, pos));
            g.Deck.Insert(pos, TBomb);
            ClearPeeks(g);
            g.BombSeat = -1;
            AddEvent(g, "placed", s, TBomb, 0);
            ConsumeTurn(g, now);
            return "ok";
        }

        static void BotTurn(Game g, int s, long now)
        {
            var seat = g.Seats[s];
            seat.BotAt = now + Rng.Next(1500, 3200);
            bool danger = seat.Peek != null && now < seat.PeekEnds && seat.Peek.Length > 0 && seat.Peek[0] == TBomb;
            if (seat.BotPlays < 3)
            {
                int pick = -1;
                if (danger)
                {
                    int[] order = { TSkip, TAttack, TReverse, TShuffle, TBottom };
                    foreach (var c in order) if (seat.Hand.Contains(c)) { pick = c; break; }
                }
                else if (seat.Hand.Contains(TFuture) && seat.Peek == null && Rng.Next(100) < 50) pick = TFuture;
                else if (Rng.Next(100) < 35)
                {
                    var options = new List<int>();
                    foreach (var c in new int[] { TSkip, TAttack, TReverse, TShuffle }) if (seat.Hand.Contains(c)) options.Add(c);
                    if (options.Count > 0) pick = options[Rng.Next(options.Count)];
                }
                if (pick >= 0)
                {
                    seat.BotPlays++;
                    if (PlayCard(g, s, pick, now) == "ok") return;
                }
            }
            DrawCard(g, s, false, now);
        }

        static void TickGame(Game g, long now)
        {
            if (g.Over) return;
            foreach (var seat in g.Seats)
                if (seat.Peek != null && now >= seat.PeekEnds) { seat.Peek = null; g.Dirty = true; }
            if (g.Phase == "play")
            {
                var seat = g.Seats[g.Turn];
                if (now >= g.TurnEnds)
                {
                    seat.Strikes++;
                    AddEvent(g, "timeout", g.Turn, -1, seat.Strikes);
                    if (seat.Strikes >= MaxStrikes) Eliminate(g, g.Turn, now, false);
                    else DrawCard(g, g.Turn, false, now);
                }
                else if (seat.Bot && now >= seat.BotAt) BotTurn(g, g.Turn, now);
            }
            else if (g.Phase == "give")
            {
                var giver = g.Seats[g.GiveSeat];
                if (!giver.Alive || giver.Hand.Count == 0 || !g.Seats[g.GiveTo].Alive)
                {
                    g.Phase = "play";
                    g.GiveSeat = -1;
                    g.GiveTo = -1;
                    g.Dirty = true;
                }
                else if (now >= g.GiveEnds)
                {
                    GiveCard(g, g.GiveSeat, -1, now);
                }
                else if (giver.Bot && now >= giver.BotAt) GiveCard(g, g.GiveSeat, BotGiveChoice(giver), now);
            }
            else if (g.Phase == "nope")
            {
                if (now >= g.PendEnds) { ResolvePending(g, now); return; }
                for (int i = 0; i < g.Seats.Count; i++)
                {
                    var seat = g.Seats[i];
                    if (seat.BotNopeAt != 0 && now >= seat.BotNopeAt)
                    {
                        seat.BotNopeAt = 0;
                        PlayNope(g, i, now);
                        break;
                    }
                }
            }
            else if (g.Phase == "bomb")
            {
                var seat = g.Seats[g.BombSeat];
                if (now >= g.BombEnds) Eliminate(g, g.BombSeat, now, true);
                else if (seat.Bot && g.BombCan && now >= seat.BotAt) DoDefuse(g, g.BombSeat, now);
            }
            else if (g.Phase == "place")
            {
                var seat = g.Seats[g.BombSeat];
                if (now >= g.PlaceEnds || (seat.Bot && now >= seat.BotAt)) PlaceBomb(g, g.BombSeat, Rng.Next(g.Deck.Count + 1), now);
            }
        }

        static void GameTick(long now)
        {
            foreach (var g in Games.Values.ToList())
            {
                if (g.Over)
                {
                    if (now - g.OverAt > OverKeepMs)
                    {
                        foreach (var seat in g.Seats)
                        {
                            User u;
                            if (!seat.Bot && Users.TryGetValue(seat.Uid, out u) && u.GameId == g.Id) u.GameId = 0;
                        }
                        Games.Remove(g.Id);
                        continue;
                    }
                }
                else
                {
                    try { TickGame(g, now); }
                    catch (Exception e) { Console.WriteLine("game tick: " + e); }
                }
                if (g.Dirty || now - g.LastPush > 2000) PushGame(g, now);
            }
        }

        static void PushGame(Game g, long now)
        {
            g.Dirty = false;
            g.LastPush = now;
            for (int i = 0; i < g.Seats.Count; i++)
            {
                var seat = g.Seats[i];
                User u;
                if (seat.Bot || !Users.TryGetValue(seat.Uid, out u) || u.Conn == null || u.GameId != g.Id) continue;
                u.Conn.Out.Writer.TryWrite(GameJson(g, i, now));
            }
        }

        static long Left(long target, long now)
        {
            return Math.Max(0, target - now);
        }

        static string GameJson(Game g, int viewer, long now)
        {
            var b = new StringBuilder("J {\"t\":\"g\",\"on\":true,\"id\":");
            b.Append(g.Id).Append(",\"phase\":").Append(Q(g.Phase)).Append(",\"turn\":").Append(g.Turn).Append(",\"tl\":").Append(g.TurnsLeft)
             .Append(",\"dir\":").Append(g.Dir).Append(",\"deck\":").Append(g.Deck.Count).Append(",\"left\":").Append(g.Phase == "play" || g.Phase == "nope" ? Left(g.TurnEnds, now) : 0)
             .Append(",\"nl\":").Append(g.Phase == "nope" ? Left(g.PendEnds, now) : 0)
             .Append(",\"pend\":{\"s\":").Append(g.Phase == "nope" ? g.PendSeat : -1).Append(",\"c\":").Append(g.Phase == "nope" ? g.PendCard : -1)
             .Append(",\"x\":").Append(g.PendCancelled ? 1 : 0).Append(",\"n\":").Append(g.PendCount).Append(",\"last\":").Append(g.Phase == "nope" ? g.PendLast : -1).Append('}')
             .Append(",\"give\":{\"s\":").Append(g.Phase == "give" ? g.GiveSeat : -1).Append(",\"to\":").Append(g.Phase == "give" ? g.GiveTo : -1)
             .Append(",\"l\":").Append(g.Phase == "give" ? Left(g.GiveEnds, now) : 0).Append('}')
             .Append(",\"tg\":").Append(g.Phase == "nope" ? g.PendTarget : -1)
             .Append(",\"bomb\":{\"s\":").Append(g.Phase == "bomb" || g.Phase == "place" ? g.BombSeat : -1)
             .Append(",\"l\":").Append(g.Phase == "bomb" ? Left(g.BombEnds, now) : g.Phase == "place" ? Left(g.PlaceEnds, now) : 0)
             .Append(",\"can\":").Append(g.BombCan ? "true" : "false").Append('}')
             .Append(",\"me\":").Append(viewer).Append(",\"hand\":[");
            if (viewer >= 0 && viewer < g.Seats.Count) b.Append(string.Join(",", g.Seats[viewer].Hand));
            b.Append("],\"peek\":[");
            if (viewer >= 0 && viewer < g.Seats.Count && g.Seats[viewer].Peek != null) b.Append(string.Join(",", g.Seats[viewer].Peek));
            b.Append("],\"seats\":[");
            for (int i = 0; i < g.Seats.Count; i++)
            {
                var seat = g.Seats[i];
                User u = null;
                if (!seat.Bot) Users.TryGetValue(seat.Uid, out u);
                bool away = !seat.Bot && (u == null || u.Conn == null || (u.AwayAt != 0 && now - u.AwayAt >= 3000));
                if (i > 0) b.Append(',');
                b.Append("{\"uid\":").Append(seat.Uid).Append(",\"name\":").Append(Q(seat.Name)).Append(",\"role\":").Append(Q(seat.Role))
                 .Append(",\"av\":").Append(seat.AvatarVer).Append(",\"glow\":").Append(seat.Glow ? "true" : "false")
                 .Append(",\"bot\":").Append(seat.Bot ? "true" : "false").Append(",\"alive\":").Append(seat.Alive ? "true" : "false")
                 .Append(",\"cards\":").Append(seat.Hand.Count).Append(",\"st\":").Append(seat.Strikes)
                 .Append(",\"away\":").Append(away ? "true" : "false").Append(",\"pl\":").Append(seat.Place).Append('}');
            }
            b.Append("],\"disc\":[");
            int start = Math.Max(0, g.Discard.Count - 5);
            b.Append(string.Join(",", g.Discard.Skip(start)));
            b.Append("],\"ev\":[");
            for (int i = 0; i < g.Events.Count; i++)
            {
                var e = g.Events[i];
                int c = e.C;
                if ((e.K == "draw" || e.K == "drawb") && e.S != viewer) c = -1;
                if (e.K == "give" && e.S != viewer && e.X != viewer) c = -1;
                if (i > 0) b.Append(',');
                b.Append("{\"q\":").Append(e.Seq).Append(",\"k\":").Append(Q(e.K)).Append(",\"s\":").Append(e.S).Append(",\"c\":").Append(c).Append(",\"x\":").Append(e.X).Append('}');
            }
            b.Append("],\"chat\":[");
            for (int i = 0; i < g.Chats.Count; i++)
            {
                var c = g.Chats[i];
                if (i > 0) b.Append(',');
                b.Append("{\"q\":").Append(c.Seq).Append(",\"s\":").Append(c.S).Append(",\"x\":").Append(Q(c.Text)).Append('}');
            }
            b.Append("],\"pr\":").Append(g.Practice ? "true" : "false").Append(",\"ov\":").Append(g.Over ? "true" : "false").Append(",\"res\":[");
            for (int i = 0; i < g.Results.Count; i++)
            {
                var r = g.Results[i];
                if (i > 0) b.Append(',');
                b.Append("{\"s\":").Append(r[0]).Append(",\"pl\":").Append(r[1]).Append(",\"coins\":").Append(r[2]).Append(",\"pts\":").Append(r[3]).Append('}');
            }
            return b.Append("]}").ToString();
        }

        static string GameAct(User me, int n, string a, JsonElement p)
        {
            Game g;
            if (me.GameId == 0 || !Games.TryGetValue(me.GameId, out g)) return Res(n, false, "no_game");
            int s = g.Seats.FindIndex(x => !x.Bot && x.Uid == me.Id);
            if (s < 0) return Res(n, false, "no_game");
            long now = Environment.TickCount64;
            if (a == "g_exit")
            {
                if (g.Over) { me.GameId = 0; return Res(n, true, ""); }
                return Res(n, false, "invalid");
            }
            if (g.Over) return Res(n, false, "game_over");
            string result;
            switch (a)
            {
                case "g_draw":
                    if (g.Phase != "play" || g.Turn != s || !g.Seats[s].Alive) { result = "not_turn"; break; }
                    g.Seats[s].Strikes = 0;
                    DrawCard(g, s, false, now);
                    result = "ok";
                    break;
                case "g_play":
                    result = PlayCard(g, s, Num(p, "card"), now, p.TryGetProperty("target", out _) ? Num(p, "target") : -1);
                    break;
                case "g_give":
                    result = GiveCard(g, s, Num(p, "card"), now);
                    break;
                case "g_nope":
                    result = PlayNope(g, s, now);
                    break;
                case "g_defuse":
                    result = DoDefuse(g, s, now);
                    break;
                case "g_place":
                    result = PlaceBomb(g, s, Num(p, "pos"), now);
                    break;
                case "g_chat":
                {
                    string text = Str(p, "text").Trim();
                    if (text.Length == 0) { result = "invalid"; break; }
                    if (text.Length > 60) text = text.Substring(0, 60);
                    g.Seq++;
                    g.Chats.Add(new GChat { Seq = g.Seq, S = s, Text = text });
                    if (g.Chats.Count > 8) g.Chats.RemoveAt(0);
                    g.Dirty = true;
                    result = "ok";
                    break;
                }
                case "g_leave":
                    me.GameId = 0;
                    Eliminate(g, s, now, false);
                    result = "ok";
                    break;
                default:
                    result = "invalid";
                    break;
            }
            return Res(n, result == "ok", result == "ok" ? "" : result);
        }

        static string BotAdd(User me, int n, Lobby lobby)
        {
            if (me.Role != "creator") return Res(n, false, "denied");
            if (lobby == null) return Res(n, false, "no_lobby");
            if (lobby.InGame) return Res(n, false, "invalid");
            if (lobby.Members.Count >= 4) return Res(n, false, "full");
            int id = nextBot--;
            int number = 1;
            foreach (var m in lobby.Members) { User o; if (Users.TryGetValue(m, out o) && o.IsBot) number++; }
            var bot = new User { Id = id, IsBot = true, Name = "ربات " + number, Role = "user", Ready = true };
            Users[id] = bot;
            lobby.Members.Add(id);
            MarkLobby(lobby.Id);
            return Res(n, true, "");
        }

        static string BotRemove(User me, int n, Lobby lobby, int target)
        {
            if (me.Role != "creator") return Res(n, false, "denied");
            if (lobby == null) return Res(n, false, "no_lobby");
            if (lobby.InGame) return Res(n, false, "invalid");
            User bot;
            if (!Users.TryGetValue(target, out bot) || !bot.IsBot || !lobby.Members.Contains(target)) return Res(n, false, "invalid");
            lobby.Members.Remove(target);
            Users.Remove(target);
            MarkLobby(lobby.Id);
            return Res(n, true, "");
        }

        static async Task<string> TakeStake(List<User> humans)
        {
            var items = humans.Select(u => new int[] { u.Id, -Stake, 0, 0, 0, 0 }).ToList();
            var answer = await SettleOnce(items, true, "");
            if (answer == "no_coins") return "member_coins";
            return answer;
        }

        static async Task<string> SettleOnce(List<int[]> items, bool check, string key)
        {
            if (ServerSecret == "") { Console.WriteLine("settle: GE_SERVER_SECRET is empty"); return "no_secret"; }
            try
            {
                var list = items.Select(x => new Dictionary<string, int> { { "uid", x[0] }, { "coins", x[1] }, { "points", x[2] }, { "wins", x[3] }, { "games", x[4] }, { "minutes", x[5] } }).ToList();
                var body = JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    { "p", new Dictionary<string, object> { { "action", "srv_settle" }, { "secret", ServerSecret }, { "check", check }, { "ref", key }, { "items", list } } }
                });
                using var req = new HttpRequestMessage(HttpMethod.Post, SupaUrl + "/rest/v1/rpc/ge_api");
                req.Content = new StringContent(body, Encoding.UTF8, "application/json");
                req.Headers.Add("apikey", SupaKey);
                if (SupaKey.StartsWith("eyJ")) req.Headers.Add("Authorization", "Bearer " + SupaKey);
                using var res = await Http.SendAsync(req);
                var text = await res.Content.ReadAsStringAsync();
                if (!res.IsSuccessStatusCode) { Console.WriteLine("settle: http " + (int)res.StatusCode + " " + text); return "try_again"; }
                var doc = JsonDocument.Parse(text);
                if (doc.RootElement.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True) return "ok";
                var failure = doc.RootElement.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String ? code.GetString() : "try_again";
                Console.WriteLine("settle: refused " + failure);
                if (failure == "denied") return "bad_secret";
                if (failure == "invalid" || failure == "not_installed") return "not_installed";
                return failure;
            }
            catch (Exception e)
            {
                Console.WriteLine("settle: " + e.Message);
                return "try_again";
            }
        }

        static async Task SettleWithRetry(List<int[]> items, bool check)
        {
            string key = Guid.NewGuid().ToString("N");
            for (int i = 0; i < 5; i++)
            {
                var answer = await SettleOnce(items, check, key);
                if (answer == "ok") return;
                await Task.Delay(3000 * (i + 1));
            }
            Console.WriteLine("settle failed for game result");
        }

        static async Task Handle(TcpClient tcp)
        {
            var conn = new Conn { Tcp = tcp };
            string ip = "?";
            try { ip = ((IPEndPoint)tcp.Client.RemoteEndPoint).Address.ToString(); } catch { }
            conn.Ip = ip;

            int mine = PerIp.AddOrUpdate(ip, 1, (_, n) => n + 1);
            int now = Interlocked.Increment(ref total);
            Console.WriteLine("connect from " + ip + " (clients now " + now + ")");
            if (now > MaxClients || mine > MaxPerIp)
            {
                Release(conn);
                return;
            }

            tcp.NoDelay = true;
            tcp.ReceiveTimeout = 0;
            tcp.SendTimeout = 5000;

            using var cts = new CancellationTokenSource();
            var stream = tcp.GetStream();
            var writer = Task.Run(async () =>
            {
                try
                {
                    var reader = conn.Out.Reader;
                    while (await reader.WaitToReadAsync(cts.Token))
                    {
                        while (reader.TryRead(out var line))
                        {
                            var bytes = Encoding.UTF8.GetBytes(line + "\n");
                            await stream.WriteAsync(bytes, 0, bytes.Length, cts.Token);
                        }
                    }
                }
                catch { }
                cts.Cancel();
            });

            var commands = Task.Run(async () =>
            {
                try
                {
                    var reader = conn.Cmd.Reader;
                    while (await reader.WaitToReadAsync(cts.Token))
                    {
                        while (reader.TryRead(out var text))
                        {
                            try { await Command(conn, text); }
                            catch (Exception e) { Console.WriteLine("cmd: " + e.Message); }
                        }
                    }
                }
                catch { }
            });

            try
            {
                var buffer = new byte[1024];
                Task<int> pendingRead = null;
                var line = new List<byte>();
                while (!cts.IsCancellationRequested && !conn.Dead)
                {
                    if (pendingRead == null) pendingRead = stream.ReadAsync(buffer, 0, buffer.Length, cts.Token);
                    var timeout = Task.Delay(15000, cts.Token);
                    var first = await Task.WhenAny(pendingRead, timeout);
                    if (first != pendingRead)
                    {
                        if (Environment.TickCount64 - conn.LastSeen > IdleMs) break;
                        continue;
                    }
                    var read = pendingRead;
                    pendingRead = null;
                    int n = await read;
                    if (n <= 0) break;
                    conn.LastSeen = Environment.TickCount64;
                    for (int i = 0; i < n; i++)
                    {
                        byte ch = buffer[i];
                        if (ch == (byte)'\n')
                        {
                            var text = Encoding.UTF8.GetString(line.ToArray()).Trim();
                            line.Clear();
                            Process(conn, text);
                        }
                        else if (ch != (byte)'\r')
                        {
                            line.Add(ch);
                            if (line.Count > MaxLine) throw new InvalidDataException("line too long");
                        }
                    }
                }
            }
            catch { }
            finally
            {
                cts.Cancel();
                conn.Out.Writer.TryComplete();
                conn.Cmd.Writer.TryComplete();
                lock (G)
                {
                    var user = conn.User;
                    if (user != null && user.Conn == conn)
                    {
                        user.Conn = null;
                        user.DropAt = Environment.TickCount64 + GraceMs;
                        MarkLobby(user.LobbyId);
                    }
                }
                try { await writer; } catch { }
                Release(conn);
            }
        }

        static void Process(Conn c, string line)
        {
            if (line.Length == 0) return;
            if (line == "P") { c.Out.Writer.TryWrite("O"); return; }
            if (line.StartsWith("V "))
            {
                if (AllowVoice(c)) RelayVoice(c, line.Substring(2));
                return;
            }
            if (line.StartsWith("J ") && line.Length < 700)
            {
                if (!Allow(c)) return;
                c.Cmd.Writer.TryWrite(line);
            }
        }

        static void Release(Conn c)
        {
            try { c.Tcp.Close(); } catch { }
            Interlocked.Decrement(ref total);
            PerIp.AddOrUpdate(c.Ip ?? "?", 0, (_, n) => Math.Max(0, n - 1));
        }
    }
}
