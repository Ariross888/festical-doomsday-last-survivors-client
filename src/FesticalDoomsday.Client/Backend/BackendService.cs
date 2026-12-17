using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Net;
using System.Text.Json.Nodes;
using System.Text.Json;
using System.Text.RegularExpressions;
using FesticalDoomsday.Client.Models;
using FesticalDoomsday.Client.Services;
using System.Threading.Tasks;

namespace FesticalDoomsday.Client.Backend;

/// <summary>One command received from the user interface.</summary>
internal sealed class BackendCommand
{
    public string Action { get; init; } = string.Empty;
    public string? Account { get; init; }
    public TaskCompletionSource<AutoReconnectManager.Outcome>? ReconnectCompletion
{
    get;
    init;
}
    public string? CapturePath { get; init; }
    public string? CustomServerHost { get; init; }
    public bool? Enabled { get; init; }
    public string? Mode { get; init; }
    /// <summary>GrowUP target: also run the Research Lab queue.</summary>
    public bool? Research { get; init; }
    /// <summary>GrowUP target: also feed hero EXP manuals to the roster heroes.</summary>
    public bool? Heroes { get; init; }
    /// <summary>GrowUP may use resource packs from the bag without prompting.</summary>
    public bool? UseBagResources { get; init; }
    public string? RequestId { get; init; }
    public bool? Approved { get; init; }
    public ulong? GuildId { get; init; }
    public string? GuildName { get; init; }
    public uint? ItemId { get; init; }
    public uint? Count { get; init; }
    public ulong? TargetId { get; init; }
    public ulong? BuildingId { get; init; }
    public uint? QueueIndex { get; init; }
    public uint? SubType { get; init; }
    public ulong? Amount { get; init; }
    public JsonElement? FarmPlan { get; init; }

    /// <summary>Generation token of an internal auto-disconnect/reconnect cycle command (0 = not a cycle command).</summary>
    public int AutoCycleGeneration { get; init; }

    /// <summary>Generation token of an internal fleet reward-collection command (0 = not a collect command).</summary>
    public int GiftCollectGeneration { get; init; }

    /// <summary>Generation token of an internal fleet alliance-technology donation command (0 = not a donation command).</summary>
    public int AllianceTechGeneration { get; init; }

    public static BackendCommand? Parse(string line)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(line);
        }

        catch (JsonException)
        {
            return null;
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;
            return new BackendCommand
            {
                Action = GetString(root, "action") ?? string.Empty,
                Account = GetString(root, "account"),
                CapturePath = GetString(root, "capture_path"),
                CustomServerHost = GetString(root, "custom_server_host"),
                Enabled = root.TryGetProperty("enabled", out var enabled) &&
                         enabled.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? enabled.GetBoolean()
                    : null,
                Mode = GetString(root, "mode"),
                Research = root.TryGetProperty("research", out var research) &&
                           research.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? research.GetBoolean()
                    : null,
                Heroes = root.TryGetProperty("heroes", out var heroes) &&
                         heroes.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? heroes.GetBoolean()
                    : null,
                UseBagResources = root.TryGetProperty("use_bag_resources", out var useBagResources) &&
                                  useBagResources.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? useBagResources.GetBoolean()
                    : null,
                RequestId = GetString(root, "request_id"),
                Approved = root.TryGetProperty("approved", out var approved) &&
                            approved.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? approved.GetBoolean()
                    : null,
                GuildId = root.TryGetProperty("guild_id", out var guildId) &&
                          guildId.ValueKind == JsonValueKind.Number &&
                          guildId.TryGetUInt64(out var id)
                    ? id
                    : null,
                GuildName = GetString(root, "guild_name"),
                ItemId = ReadUInt(root, "item_id"),
                Count = ReadUInt(root, "count"),
                TargetId = ReadULong(root, "target_id"),
                BuildingId = ReadULong(root, "building_id"),
                QueueIndex = ReadUInt(root, "queue_index"),
                SubType = ReadUInt(root, "sub_type"),
                Amount = ReadULong(root, "amount"),
                FarmPlan = root.TryGetProperty("plan", out var farmPlan) &&
                           farmPlan.ValueKind == JsonValueKind.Object
                    ? farmPlan.Clone()
                    : null
            };
        }
    }

    private static string? GetString(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value))
            return null;
        // A JSON null has to stay null: "no custom server" is signalled by a
        // null custom_server_host, and an empty string would be read as a
        // custom server request with an empty host.
        if (value.ValueKind == JsonValueKind.Null)
            return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString();
    }

    private static ulong? ReadULong(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value))
            return null;
        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetUInt64(out var number) => number,
            JsonValueKind.String when ulong.TryParse(value.GetString(), out var number) => number,
            _ => null
        };
    }

    private static uint? ReadUInt(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value))
            return null;
        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetUInt32(out var number) => number,
            JsonValueKind.String when uint.TryParse(value.GetString(), out var number) => number,
            _ => null
        };
    }
}

/// <summary>Raised when the LoginServer or GameServer rejects an existing login session.</summary>
internal sealed class LoginSessionRejectedException : InvalidOperationException
{
    public ulong? ErrorCode { get; }

    public LoginSessionRejectedException(string message, ulong? errorCode = null)
        : base(message)
    {
        ErrorCode = errorCode;
    }
}

/// <summary>
/// BackendService.cs - the shared backend that serves every account.
///
/// The wire codec (Protocol.cs) and the socket client (GameClient.cs) mirror
/// the Python originals; only the orchestration changed. Instead of one
/// interpreter per account, this service keeps every account connection inside
/// a single process:
///
///   * one worker thread per account   - commands for an account stay ordered,
///   * one receiver thread per account - only while that account is connected,
///   * one output lock                 - JSON lines from all threads stay intact.
///
/// Commands arrive as JSON lines and every event is emitted as a JSON line that
/// carries an "account" id, which is the account JSON path supplied by the
/// client. Ported from wpf_backend.py.
/// </summary>
public sealed class BackendService : IDisposable
{
    // The alliance help modes selected by the UI. "human" keeps the
    // game-looking cadence, "fast" randomizes a short delay, and "instant"
    // sends as soon as the list arrives.
    private const string AllianceHelpModeHuman = "human";
    private const string AllianceHelpModeFast = "fast";
    private const string AllianceHelpModeInstant = "instant";
    private const string AllianceHelpModeDisabled = "disabled";
    private const double AllianceListRequestInterval = 2.0;
    private const double AllianceHelpCooldown = 5.0;
    private const double AllianceHelpFastMinDelay = 0.1;
    private const double AllianceHelpFastMaxDelay = 0.5;
    private const double GuildRefreshInterval = 20.0;

    private static readonly Dictionary<(string Host, int Port), int> KnownGameServerPortOffsets = new()
    {
        [("34.187.190.254", 10294)] = -710,
        [("34.187.190.254", 22475)] = 11470,
        [("34.187.190.254", 22474)] = 11470,
        [("34.187.190.254", 22355)] = 11350,
        [("34.187.190.254", 22724)] = 11720,
        [("34.187.190.254", 22725)] = 11720
    };
    private AutoReconnectManager? _autoReconnect;
    
    private readonly BlockingCollection<string> _commands = new();
    private readonly ConcurrentDictionary<string, Account> _accounts = new();
    private readonly object _outputLock = new();
    private readonly object _accountsLock = new();
    private Thread? _mainThread;
    private volatile bool _running;
    private readonly object _startLock = new();
    private bool _disposed;

    // ---- fleet reward collection (Auto Collect Rewards) ---------------------
    // One scheduler thread for the whole fleet: every GiftCollectInterval it
    // walks the connected accounts one by one (never burst-collecting every
    // account at once) and waits for each account's collect sequence to
    // finish before moving to the next.
    private const double GiftCollectIntervalSeconds = 1800;
    private readonly object _giftCollectLock = new();
    private volatile bool _giftCollectEnabled;
    private volatile bool _giftCollectStop = true;
    private int _giftCollectGeneration;
    private double _giftCollectNextRunAt;
    private Thread? _giftCollectThread;
    private readonly ManualResetEventSlim _giftCollectWake = new(false);

    // ---- fleet alliance technology donation ----------------------------------
    // One scheduler thread for the whole fleet: every AllianceTechInterval it
    // walks the connected accounts one by one and waits for each account's
    // donation sequence to finish before moving to the next. Donation
    // chances regenerate one per 20 minutes (see AllianceTechCatalog), so an
    // hourly pass donates whatever accumulated since the last one.
    private const double AllianceTechIntervalSeconds = 3600;
    private readonly object _allianceTechLock = new();
    private volatile bool _allianceTechEnabled;
    private volatile bool _allianceTechStop = true;
    private int _allianceTechGeneration;
    private double _allianceTechNextRunAt;
    private Thread? _allianceTechThread;
    private readonly ManualResetEventSlim _allianceTechWake = new(false);

    /// <summary>Raised for every event; the payload is one JSON line.</summary>
    public event Action<string>? Output;

    public bool IsRunning => _running;

    public void Start()
    {
        lock (_startLock)
        {
            if (_running)
                return;
            _running = true;
            _mainThread = new Thread(MainLoop) { IsBackground = true, Name = "backend-commands" };
            _mainThread.Start();
        }

        lock (_giftCollectLock)
        {
            _giftCollectEnabled = AppLog.GiftCollectEnabled;
            _giftCollectNextRunAt = Monotonic.Now + (AppLog.GiftCollectEnabled ? 30 : GiftCollectIntervalSeconds);
        }
        EnsureGiftCollectWorker();

        lock (_allianceTechLock)
        {
            _allianceTechEnabled = AppLog.AllianceTechEnabled;
            _allianceTechNextRunAt = Monotonic.Now + (AppLog.AllianceTechEnabled ? 30 : AllianceTechIntervalSeconds);
        }
        EnsureAllianceTechWorker();

        Emit("ready", null);
    }

    /// <summary>Queue one command (a JSON line) for the backend.</summary>
    public void Send(string line)
    {
        try
        {
            _commands.Add(line);
        }
        catch (ObjectDisposedException)
        {
            // The backend is shutting down.
        }
        catch (InvalidOperationException)
        {
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _running = false;
        _giftCollectStop = true;
        _giftCollectWake.Set();
        _allianceTechStop = true;
        _allianceTechWake.Set();
        try
        {
            _commands.CompleteAdding();
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            _mainThread?.Join(2000);
        }
        catch (Exception)
        {
            // Nothing else to do while tearing down.
        }

        ShutdownAll();
        _commands.Dispose();
    }

    // --------------------------------------------------------------------------
    // output
    // --------------------------------------------------------------------------
    private void Emit(string kind, string? account, JsonObject? data = null)
    {
        var payload = new JsonObject { ["type"] = kind };
        if (account is not null)
            payload["account"] = account;
        if (data is not null)
        {
            foreach (var property in data.ToList())
                payload[property.Key] = property.Value?.DeepClone();
        }

        string line;
        try
        {
            line = payload.ToJsonString();
        }
        catch (Exception)
        {
            return;
        }

        // The whole emission is serialized so that events from all accounts
        // reach the interface in the order they were produced.
        lock (_outputLock)
        {
            try
            {
                Output?.Invoke(line);
            }
            catch (Exception)
            {
                // A failing UI subscriber must never kill a backend/reader thread.
            }
        }
    }

    // --------------------------------------------------------------------------
    // command loop
    // --------------------------------------------------------------------------
    private void MainLoop()
    {
        try
        {
            foreach (var line in _commands.GetConsumingEnumerable())
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                var command = BackendCommand.Parse(line);
                if (command is null)
                {
                    Emit("error", null, new JsonObject { ["message"] = "Invalid backend command." });
                    continue;
                }

                if (command.Action == "shutdown")
                    break;
                if (command.Action == "ping")
                {
                    Emit("pong", null);
                    continue;
                }

                if (command.Action == "gift_collect_set")
                {
                    if (command.Enabled is null)
                    {
                        Emit("error", null, new JsonObject
                        {
                            ["message"] = "gift_collect_set needs an enabled flag."
                        });
                        continue;
                    }

                    SetGiftCollectEnabled(command.Enabled.Value);
                    continue;
                }

                if (command.Action == "alliance_tech_set")
                {
                    if (command.Enabled is null)
                    {
                        Emit("error", null, new JsonObject
                        {
                            ["message"] = "alliance_tech_set needs an enabled flag."
                        });
                        continue;
                    }

                    SetAllianceTechEnabled(command.Enabled.Value);
                    continue;
                }

                if (string.IsNullOrEmpty(command.Account))
                {
                    Emit("error", null, new JsonObject { ["message"] = "Backend command is missing an account id." });
                    continue;
                }

                if (command.Action == "connect")
                {
                    GetAccount(command.Account).Enqueue(command);
                    continue;
                }

                if (command.Action == "remove")
                {
                    if (!RemoveAccount(command.Account))
                        Emit("error", command.Account, new JsonObject { ["message"] = "Unknown account." });
                    continue;
                }

                var account = FindAccount(command.Account);
                if (account is null)
                {
                    Emit("error", command.Account,
                        new JsonObject { ["message"] = "Unknown account; connect it first." });
                    continue;
                }

                account.Enqueue(command);
            }
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            _running = false;
            _giftCollectStop = true;
            _giftCollectWake.Set();
            _allianceTechStop = true;
            _allianceTechWake.Set();
            ShutdownAll();
        }
    }

    private Account GetAccount(string accountId)
    {
        lock (_accountsLock)
        {
            if (_accounts.TryGetValue(accountId, out var account))
                return account;
            account = new Account(accountId, Emit, () =>
            {
                GiftCollectNoteAccountConnected();
                AllianceTechNoteAccountConnected();
            });
            _accounts[accountId] = account;
            return account;
        }
    }

    private Account? FindAccount(string accountId)
    {
        lock (_accountsLock)
        {
            return _accounts.GetValueOrDefault(accountId);
        }
    }

    // Turning a fleet feature off must also stop the pass that is in flight
    // on the current account, not just skip the next accounts: the account
    // command thread checks its cancel flag between steps/donations.
    private void CancelGiftCollectPasses()
    {
        List<Account> accounts;
        lock (_accountsLock)
            accounts = _accounts.Values.ToList();
        foreach (var account in accounts)
            account.CancelGiftCollectPass();
    }

    private void CancelAllianceTechPasses()
    {
        List<Account> accounts;
        lock (_accountsLock)
            accounts = _accounts.Values.ToList();
        foreach (var account in accounts)
            account.CancelAllianceTechPass();
    }

    private bool RemoveAccount(string accountId)
    {
        Account? account;
        lock (_accountsLock)
        {
            if (!_accounts.TryGetValue(accountId, out account))
                return false;
            _accounts.TryRemove(accountId, out _);
        }

        account?.Shutdown();
        return true;
    }

    // ---- fleet reward collection (Auto Collect Rewards) --------------------

    private void SetGiftCollectEnabled(bool enabled)
    {
        lock (_giftCollectLock)
        {
            _giftCollectEnabled = enabled;
            _giftCollectGeneration++;
            if (enabled)
                _giftCollectNextRunAt = Monotonic.Now + 10;
        }

        if (!enabled)
            CancelGiftCollectPasses();

        AppLog.SaveGiftCollect(enabled);
        EnsureGiftCollectWorker();
        _giftCollectWake.Set();
        Emit("gift_collect_state", null, new JsonObject
        {
            ["enabled"] = enabled,
            ["state"] = enabled ? "waiting" : "off"
        });
        Emit("log", null, new JsonObject
        {
            ["level"] = "info",
            ["message"] = enabled
                ? "Auto Collect Rewards enabled: rewards will be collected on every connected account every 30 minutes."
                : "Auto Collect Rewards disabled."
        });
    }

    private void GiftCollectNoteAccountConnected()
    {
        if (!_giftCollectEnabled)
            return;
        lock (_giftCollectLock)
        {
            var due = Monotonic.Now + 10;
            if (due < _giftCollectNextRunAt)
                _giftCollectNextRunAt = due;
        }

        _giftCollectWake.Set();
    }

    private void EnsureGiftCollectWorker()
    {
        _giftCollectStop = false;
        if (_giftCollectThread is { IsAlive: true })
            return;
        _giftCollectThread = new Thread(GiftCollectLoop) { IsBackground = true, Name = "gift-collect" };
        _giftCollectThread.Start();
    }

    private void GiftCollectLoop()
    {
        while (!_giftCollectStop)
        {
            try
            {
                double waitSeconds;
                bool enabled;
                lock (_giftCollectLock)
                {
                    enabled = _giftCollectEnabled;
                    if (!enabled)
                    {
                        // Park until toggled. Resetting under the same lock the
                        // toggle takes for its state change (it Sets the event
                        // right after) means no wake-up can be lost — and the
                        // manual-reset event does not stay perpetually set,
                        // which would make Wait() return instantly and spin
                        // this thread while collection is off.
                        _giftCollectWake.Reset();
                        waitSeconds = -1;
                    }
                    else
                    {
                        waitSeconds = _giftCollectNextRunAt - Monotonic.Now;
                        if (waitSeconds > 0)
                            _giftCollectWake.Reset();
                    }
                }

                if (!enabled)
                {
                    _giftCollectWake.Wait();
                    continue;
                }

                if (waitSeconds > 0)
                {
                    _giftCollectWake.Wait(TimeSpan.FromSeconds(waitSeconds));
                    continue;
                }

                RunGiftCollectPass();
                lock (_giftCollectLock)
                    _giftCollectNextRunAt = Monotonic.Now + GiftCollectIntervalSeconds;
            }
            catch (Exception exception)
            {
                // A bad pass must never kill the scheduler thread. Push the
                // next attempt out instead of retrying in a hot loop.
                try
                {
                    Emit("log", null, new JsonObject
                    {
                        ["level"] = "warn",
                        ["message"] = $"Reward collection pass failed: {exception.Message}"
                    });
                }
                catch (Exception)
                {
                }

                lock (_giftCollectLock)
                {
                    var retryAt = Monotonic.Now + 60;
                    if (_giftCollectNextRunAt < retryAt)
                        _giftCollectNextRunAt = retryAt;
                }

                Thread.Sleep(5000);
            }
        }
    }

    private void RunGiftCollectPass()
    {
        int generation;
        lock (_giftCollectLock)
            generation = _giftCollectGeneration;

        Emit("gift_collect_state", null, new JsonObject
        {
            ["enabled"] = true,
            ["state"] = "running"
        });

        List<Account> accounts;
        lock (_accountsLock)
            accounts = _accounts.Values.ToList();
        accounts.Sort((left, right) => string.Compare(left.Id, right.Id, StringComparison.Ordinal));

        var collectedAccounts = 0;
        var skipped = 0;
        var failed = 0;
        foreach (var account in accounts)
        {
            if (_giftCollectStop || !_giftCollectEnabled)
                break;
            lock (_giftCollectLock)
            {
                if (generation != _giftCollectGeneration)
                    break;
            }

            // The snapshot may hold an account that was removed meanwhile;
            // never queue work onto a profile that is gone.
            if (!ReferenceEquals(FindAccount(account.Id), account) || !account.IsConnected)
            {
                skipped++;
                continue;
            }

            Account.GiftCollectOutcome? outcome;
            try
            {
                outcome = account.EnqueueGiftCollect(generation);
            }
            catch (Exception exception)
            {
                failed++;
                Emit("log", null, new JsonObject
                {
                    ["level"] = "warn",
                    ["message"] = $"Reward collection failed for {account.Id}: {exception.Message}"
                });
                continue;
            }

            if (outcome is null)
            {
                failed++;
            }
            else
            {
                collectedAccounts++;
                // Human-like pacing between accounts: never burst every
                // account in the same second.
                _giftCollectWake.Wait(TimeSpan.FromSeconds(1 + Random.Shared.NextDouble() * 4));
            }
        }

        Emit("gift_collect_state", null, new JsonObject
        {
            ["enabled"] = _giftCollectEnabled,
            ["state"] = "completed",
            ["collected_accounts"] = collectedAccounts,
            ["skipped_accounts"] = skipped,
            ["failed_accounts"] = failed
        });
    }

    // ---- fleet alliance technology donation ----------------------------------

    private void SetAllianceTechEnabled(bool enabled)
    {
        lock (_allianceTechLock)
        {
            _allianceTechEnabled = enabled;
            _allianceTechGeneration++;
            if (enabled)
                _allianceTechNextRunAt = Monotonic.Now + 10;
        }

        if (!enabled)
            CancelAllianceTechPasses();

        AppLog.SaveAllianceTech(enabled);
        EnsureAllianceTechWorker();
        _allianceTechWake.Set();
        Emit("alliance_tech_state", null, new JsonObject
        {
            ["enabled"] = enabled,
            ["state"] = enabled ? "waiting" : "off"
        });
        Emit("log", null, new JsonObject
        {
            ["level"] = "info",
            ["message"] = enabled
                ? "Alliance Technology enabled: every hour, all available donation chances will be donated to the marked technology on every connected account, one account at a time."
                : "Alliance Technology disabled."
        });
    }

    private void AllianceTechNoteAccountConnected()
    {
        if (!_allianceTechEnabled)
            return;
        lock (_allianceTechLock)
        {
            var due = Monotonic.Now + 10;
            if (due < _allianceTechNextRunAt)
                _allianceTechNextRunAt = due;
        }

        _allianceTechWake.Set();
    }

    private void EnsureAllianceTechWorker()
    {
        _allianceTechStop = false;
        if (_allianceTechThread is { IsAlive: true })
            return;
        _allianceTechThread = new Thread(AllianceTechLoop) { IsBackground = true, Name = "alliance-tech" };
        _allianceTechThread.Start();
    }

    private void AllianceTechLoop()
    {
        while (!_allianceTechStop)
        {
            try
            {
                double waitSeconds;
                lock (_allianceTechLock)
                {
                    if (!_allianceTechEnabled)
                    {
                        // Park until toggled. Resetting under the same lock
                        // the toggle takes for its state change (it Sets the
                        // event right after) means no wake-up can be lost.
                        _allianceTechWake.Reset();
                        waitSeconds = -1;
                    }
                    else
                    {
                        waitSeconds = _allianceTechNextRunAt - Monotonic.Now;
                        if (waitSeconds > 0)
                            _allianceTechWake.Reset();
                    }
                }

                if (!_allianceTechEnabled)
                {
                    _allianceTechWake.Wait();
                    continue;
                }

                if (waitSeconds > 0)
                {
                    _allianceTechWake.Wait(TimeSpan.FromSeconds(waitSeconds));
                    continue;
                }

                RunAllianceTechPass();
                lock (_allianceTechLock)
                    _allianceTechNextRunAt = Monotonic.Now + AllianceTechIntervalSeconds;
            }
            catch (Exception exception)
            {
                // A bad pass must never kill the scheduler thread. Push the
                // next attempt out instead of retrying in a hot loop.
                try
                {
                    Emit("log", null, new JsonObject
                    {
                        ["level"] = "warn",
                        ["message"] = $"Alliance Technology pass failed: {exception.Message}"
                    });
                }
                catch (Exception)
                {
                }

                lock (_allianceTechLock)
                {
                    var retryAt = Monotonic.Now + 60;
                    if (_allianceTechNextRunAt < retryAt)
                        _allianceTechNextRunAt = retryAt;
                }

                Thread.Sleep(5000);
            }
        }
    }

    private void RunAllianceTechPass()
    {
        int generation;
        lock (_allianceTechLock)
            generation = _allianceTechGeneration;

        Emit("alliance_tech_state", null, new JsonObject
        {
            ["enabled"] = true,
            ["state"] = "running"
        });

        List<Account> accounts;
        lock (_accountsLock)
            accounts = _accounts.Values.ToList();
        accounts.Sort((left, right) => string.Compare(left.Id, right.Id, StringComparison.Ordinal));

        var donatedAccounts = 0;
        var totalDonated = 0;
        var skipped = 0;
        var failed = 0;
        foreach (var account in accounts)
        {
            if (_allianceTechStop || !_allianceTechEnabled)
                break;
            lock (_allianceTechLock)
            {
                if (generation != _allianceTechGeneration)
                    break;
            }

            // The snapshot may hold an account that was removed meanwhile;
            // never queue work onto a profile that is gone.
            if (!ReferenceEquals(FindAccount(account.Id), account) || !account.IsConnected)
            {
                skipped++;
                continue;
            }

            Account.AllianceTechOutcome? outcome;
            try
            {
                outcome = account.EnqueueAllianceTechDonate(generation);
            }
            catch (Exception exception)
            {
                failed++;
                Emit("log", null, new JsonObject
                {
                    ["level"] = "warn",
                    ["message"] = $"Alliance Technology donation failed for {account.Id}: {exception.Message}"
                });
                continue;
            }

            if (outcome is null || outcome.Error is not null)
            {
                failed++;
            }
            else if (outcome.Donated > 0)
            {
                donatedAccounts++;
                totalDonated += outcome.Donated;
                // Human-like pacing between accounts: never burst every
                // account in the same second.
                Thread.Sleep(Random.Shared.Next(1000, 5000));
            }
        }

        Emit("alliance_tech_state", null, new JsonObject
        {
            ["enabled"] = _allianceTechEnabled,
            ["state"] = "completed",
            ["donated_accounts"] = donatedAccounts,
            ["total_donated"] = totalDonated,
            ["skipped_accounts"] = skipped,
            ["failed_accounts"] = failed
        });
    }

    private void ShutdownAll()
    {
        List<Account> accounts;
        lock (_accountsLock)
        {
            accounts = _accounts.Values.ToList();
        }

        foreach (var account in accounts)
            account.Shutdown();
    }

    // --------------------------------------------------------------------------
    // helpers shared by every account
    // --------------------------------------------------------------------------
    internal static (string Host, int Port) SplitHostPort(string value)
    {
        if (string.IsNullOrEmpty(value) || !value.Contains(':'))
            throw new ArgumentException("Invalid server address in capture.", nameof(value));
        var index = value.LastIndexOf(':');
        var host = value[..index].Trim();
        if (host.StartsWith('[') && host.EndsWith(']'))
            host = host[1..^1];
        var portText = value[(index + 1)..];
        if (string.IsNullOrEmpty(host) || !int.TryParse(portText, out var port) || port is < 1 or > 65535)
            throw new ArgumentException("Invalid server address in capture.", nameof(value));
        return (host, port);
    }

    /// <summary>
    /// Captured LoginServer first, then the game's other known login routes.
    /// A capture freezes the LoginServer that was reachable on the recording
    /// network. On another network that address can be blocked even though the
    /// rest of the game is fine, so fall back to the other routes from the
    /// game's own server_config.
    /// </summary>
    internal static List<(string Host, int Port)> LoginServerCandidates(string value)
    {
        var candidates = new List<(string, int)>();
        if (!string.IsNullOrWhiteSpace(value))
        {
            var (host, port) = SplitHostPort(value);
            candidates.Add((host, port));
        }
        foreach (var candidate in EdgeRoute.LoginServers)
        {
            if (!candidates.Contains(candidate))
                candidates.Add(candidate);
        }

        return candidates;
    }

    public static string NormalizeCustomServerHost(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("Custom server host must be a non-empty hostname or IP address.");

        var input = value.Trim();
        string host;
        int? port = null;

        if (input.StartsWith('['))
        {
            var closingBracket = input.IndexOf(']');
            if (closingBracket <= 1)
                throw new ArgumentException("Custom server contains an invalid bracketed IP address.");

            host = input[1..closingBracket];
            var remainder = input[(closingBracket + 1)..];
            if (!string.IsNullOrEmpty(remainder))
            {
                if (!remainder.StartsWith(':') || !TryParsePort(remainder[1..], out var parsedPort))
                    throw new ArgumentException("Custom server contains an invalid port.");
                port = parsedPort;
            }
        }
        else
        {
            var colonCount = input.Count(character => character == ':');
            if (colonCount == 1)
            {
                var colon = input.LastIndexOf(':');
                host = input[..colon];
                if (!TryParsePort(input[(colon + 1)..], out var parsedPort))
                    throw new ArgumentException("Custom server contains an invalid port.");
                port = parsedPort;
            }
            else
            {
                host = input;
            }
        }

        if (port is null)
            throw new ArgumentException("Custom server must include a port in host:port format.");

        const string octet = @"(?:25[0-5]|2[0-4][0-9]|1[0-9]{2}|[1-9]?[0-9])";
        var ipv4Pattern = $@"^{octet}(?:\.{octet}){{3}}$";

        if (host.Contains('.') && !Regex.IsMatch(host, ipv4Pattern))
        {
            if (host.All(character => character is >= '0' and <= '9' or '.'))
                throw new ArgumentException("A numeric dotted string is not a valid IPv4 address.");
        }
        else if (host.Contains('.'))
        {
            if (IPAddress.TryParse(host, out var ipv4Address) &&
                ipv4Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                return port is null ? host : $"{host}:{port}";
        }

        if (host.Contains(':') &&
            IPAddress.TryParse(host, out var address) &&
            address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            host = address.ToString();
            return port is null ? host : $"[{host}]:{port}";
        }

        const string label = @"[A-Za-z0-9](?:[A-Za-z0-9-]{0,61}[A-Za-z0-9])?";
        var hostname = host.EndsWith('.') ? host[..^1] : host;
        var labels = hostname.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var finalLabel = labels.Length == 0 ? string.Empty : labels[^1];
        var hasValidHostname = hostname.Length <= 253
                               && Regex.IsMatch(hostname, $"^{label}(?:\\.{label})*$")
                               && (hostname.Equals("localhost", StringComparison.OrdinalIgnoreCase)
                                   || (labels.Length >= 2
                                       && finalLabel.Length >= 2
                                       && Regex.IsMatch(finalLabel, @"^[A-Za-z]{2,63}$|^xn--[A-Za-z0-9-]+$")));
        if (!hasValidHostname)
            throw new ArgumentException("Custom server must be a valid IP address or fully qualified hostname.");

        if (port is null)
            throw new ArgumentException("Custom server must include a port in host:port format.");

        return $"{hostname}:{port}";
    }

    private static bool TryParsePort(string value, out int port)
    {
        port = 0;
        return int.TryParse(value, out port) && port is > 0 and <= 65535;
    }

    internal static (string Host, int Port) CustomServerEndpoint(JsonElement capture, string value)
    {
        var customAddress = NormalizeCustomServerHost(value);
        if (TrySplitCustomServerEndpoint(customAddress, out var host, out var port))
            return (host, port);

        throw new ArgumentException("Custom server mode requires host:port or [IPv6]:port.");
    }

    private static bool TrySplitCustomServerEndpoint(string value, out string host, out int port)
    {
        host = value;
        port = 0;

        if (value.StartsWith('['))
        {
            var closingBracket = value.IndexOf(']');
            if (closingBracket <= 1)
                return false;
            host = value[1..closingBracket];
            var remainder = value[(closingBracket + 1)..];
            return remainder.StartsWith(':') && TryParsePort(remainder[1..], out port);
        }

        if (IPAddress.TryParse(value, out _))
            return false;

        var colonCount = value.Count(character => character == ':');
        if (colonCount != 1)
            return false;

        var colon = value.LastIndexOf(':');
        host = value[..colon];
        return TryParsePort(value[(colon + 1)..], out port);
    }

    /// <summary>
    /// Return the (host, port) for the GameServer the real client would use.
    /// The LoginServer's NetAddress is a private address; the client rewrites it
    /// with the game's vn_server_edge table (kingdom to edge host, edge base
    /// port). We do the same instead of hard-coding an IP from an old capture.
    /// </summary>
    internal static (string Host, int Port) ResolveGameServerAddress(JsonElement capture, LsLoginReply session,
        EdgeTable? table)
    {
        string? capturedAddress = null;
        if (capture.TryGetProperty("game_server", out var gameServer) &&
            gameServer.ValueKind == JsonValueKind.String)
        {
            capturedAddress = gameServer.GetString();
        }

        var netIp = session.NetIp;
        var netPort = session.NetPort;
        if (!string.IsNullOrEmpty(netIp) && netPort is not null)
        {
            if (EdgeRoute.IsGlobalIp(netIp))
                return (netIp, netPort.Value);
            try
            {
                var route = EdgeRoute.RouteFor(netIp, netPort.Value, (long?)session.KingdomId, table);
                return (route.Host, route.Port);
            }
            catch (Exception)
            {
                // Fall through to the captured address.
            }

            if (string.IsNullOrEmpty(capturedAddress))
                throw new ArgumentException(
                    "LoginServer assigned a non-public GameServer address and no edge route was found.");

            var (capturedHost, capturedPort) = SplitHostPort(capturedAddress);
            int? portOffset = null;
            if (capture.TryGetProperty("ls_reply", out var replyElement) &&
                replyElement.ValueKind == JsonValueKind.Object &&
                replyElement.TryGetProperty("net_port", out var netPortValue) &&
                netPortValue.ValueKind == JsonValueKind.Number &&
                netPortValue.TryGetInt32(out var capturedNetPort) &&
                capturedNetPort is > 0 and <= 65535)
            {
                portOffset = capturedPort - capturedNetPort;
            }
            else
            {
                KnownGameServerPortOffsets.TryGetValue((capturedHost, capturedPort), out var known);
                if (known != 0 || KnownGameServerPortOffsets.ContainsKey((capturedHost, capturedPort)))
                    portOffset = known;
            }

            if (portOffset is not null)
            {
                var publicPort = netPort.Value + portOffset.Value;
                if (publicPort is <= 0 or > 65535)
                    throw new ArgumentException("LoginServer GameServer port could not be mapped to a valid public port.");
                return (capturedHost, publicPort);
            }

            return SplitHostPort(capturedAddress);
        }

        if (!string.IsNullOrEmpty(capturedAddress))
        {
            // Old captures have no NetAddress, but the kingdom is enough to
            // replace a frozen edge IP with the current edge hostname.
            if (session.KingdomId is not null && table is not null &&
                table.ByKingdom.TryGetValue((long)session.KingdomId.Value, out var row))
            {
                var (_, port) = SplitHostPort(capturedAddress);
                return (row.EdgeHost, port);
            }

            return SplitHostPort(capturedAddress);
        }

        throw new ArgumentException("LoginServer and capture did not provide a GameServer address.");
    }

    /// <summary>
    /// Errors 16605/16620 refuse the configured vehicle itself (equip/open
    /// failures) — but only when the slot actually configured one. Shared
    /// with the dispatch path so the code test stays unit-testable.
    /// </summary>
    internal static bool IsVehicleEquipRejection(int errorCode, uint vehicleId) =>
        (errorCode is 16605 or 16620) && vehicleId != 0;

    /// <summary>Find the alliance whose TAG (or [TAG]Name) matches the user's input.</summary>
    internal static GuildInfo FindSearchedGuild(string name, List<GuildInfo> guilds)
    {
        var value = name.Trim();
        if (value.Length == 0)
            throw new ArgumentException("Enter an Alliance TAG.");
        var taggedMatch = Regex.Match(
            value,
            @"\[([^\]]+)\]\s*(.+)",
            RegexOptions.CultureInvariant,
            TimeSpan.FromMilliseconds(250));
        List<GuildInfo> matches;
        if (taggedMatch.Success)
        {
            var expectedTag = taggedMatch.Groups[1].Value;
            var expectedName = taggedMatch.Groups[2].Value;
            matches = guilds
                .Where(guild => string.Equals(guild.ShortName, expectedTag, StringComparison.OrdinalIgnoreCase) &&
                                string.Equals(guild.Name, expectedName, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
        else
        {
            matches = guilds
                .Where(guild => string.Equals(guild.ShortName, value, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        var unique = matches.GroupBy(guild => guild.Id).Select(group => group.First()).ToList();
        if (unique.Count == 0)
            throw new ArgumentException("No exact Alliance TAG/name match was found in the server's search results.");
        if (unique.Count > 1)
            throw new ArgumentException("More than one Alliance matched this TAG; enter the exact [TAG]Name.");
        return unique[0];
    }

    // --------------------------------------------------------------------------
    // one account
    // --------------------------------------------------------------------------
    private sealed class Account
    {
        private readonly Action<string, string?, JsonObject?> _emit;
        private readonly BlockingCollection<BackendCommand> _queue = new();
        private readonly BlockingCollection<(ushort Opcode, byte[] Body)> _guildReplies = new();
        private readonly object _helpLock = new();
        private readonly Thread _worker;

        private volatile GameClient? _game;
        private Thread? _reader;
        private volatile bool _stopReader;
        private int _sessionGeneration;
        private volatile bool _shutdown;
        private bool _helpEnabled;
        private string _helpMode = AllianceHelpModeHuman;
        private double _lastListRequest;
        private double _lastHelpRequest;
        private double _lastGuildRequest;
        private double _helpRetryAt;
        private int _helpRetryCount;
        private readonly object _guildLock = new();
        private GuildState _guild = GuildState.Unknown;

        // ---- Bounty (Battle Royale) auto start ------------------------------
        private readonly object _bountyLock = new();
        private readonly List<HeroRecord> _heroes = new();
        private bool _heroRosterKnown;
        private readonly List<TroopRecord> _troops = new();
        /// <summary>
        /// Owned special (Custom Hub) vehicle config ids from the latest
        /// CarportVehicleBaseNotice, and whether that notice has arrived at
        /// all this session. Guarded by <see cref="_bountyLock"/> like the
        /// hero/troop rosters.
        /// </summary>
        private readonly List<uint> _specialVehicles = new();
        private bool _specialVehiclesKnown;
        private EatChickenArmy? _bountySavedArmy;
        private EatChickenArmy? _bountyArmy;
        private BountyPhase _bountyPhase = BountyPhase.Off;
        private double _bountyNextAction;
        private int _bountyError;
        private int _bountyFailures;
        private ulong _bountyRegionId;
        private volatile bool _bountyAuto;
        private Thread? _bountyWorker;
        private volatile bool _bountyWorkerStop;

        /// <summary>
        /// Set when the game answered a Bounty registration with error 14000: the
        /// account is below the mode's power requirement (or owns no usable
        /// hero/troop). From then on this account stays Bounty OFF instead of
        /// hammering the server, while every other account keeps starting matches.
        /// A fresh connection clears it, so a fixed account may try again.
        /// </summary>
        private volatile bool _bountyUnavailable;

        // ---- account identity and bag resources -----------------------------
        private readonly object _playerLock = new();
        private PlayerBaseInfo? _playerBase;

        // ---- per-session statistics (📊 form) --------------------------------
        /// <summary>Baseline/power/gather/upgrade tracking for this session.</summary>
        private readonly SessionStats _stats = new();
        private readonly CityUpgradeHistoryStore _cityUpgradeHistory;

        // ---- Trading Post (sending resources to another Commander) ----------
        /// <summary>Every castle of the loaded view, by player id.</summary>
        private readonly object _transportLock = new();
        private readonly Dictionary<ulong, WorldCastle> _castles = new();
        private uint _tradingPostLevel;
        private bool _tradingPostKnown;
        private bool _cityInfoRequested;

        // ---- city growth ---------------------------------------------------
        private readonly object _cityGrowthLock = new();
        private CityInfoSnapshot? _citySnapshot;
        private bool _cityGrowthEnabled;
        private bool _cityGrowthProbePending;

        // ---- GrowUP (automatic city building upgrades) ---------------------
        /// <summary>
        /// Bumped under <see cref="_cityGrowthLock"/> every time the city
        /// snapshot changes (info reply, queue notice, building update), so
        /// the GrowUP loop can tell fresh server state from a stale copy.
        /// </summary>
        private int _growUpSnapshotVersion;
        private readonly object _growUpLock = new();
        private volatile bool _growUpEnabled;
        private bool _growUpProbePending;
        private double _growUpNextActionAt;
        private int _growUpPlannedVersion = -1;
        private int _growUpUpgradeFailures;
        private PendingCityUpgrade? _growUpSent;
        private string _growUpLastStatusKey = string.Empty;
        private KingdomBuffInfo? _kingdomBuff;
        private double _growUpKingdomBuffNextRequestAt;
        private CityGrowthCatalog? _growUpCityCatalog;
        private BuffCatalog? _growUpBuffCatalog;
        private Thread? _growUpWorker;
        private volatile bool _growUpWorkerStop;

        // GrowUP targets chosen at start (city buildings always run when the
        // legacy mode names them; research/heroes are independent sub-loops
        // on the same worker so one target failing never stops the others).
        private bool _growUpCityEnabled;
        private bool _growUpResearchEnabled;
        private bool _growUpHeroesEnabled;
        private bool _growUpUseBagResources;
        private const int HeroNotOwnedErrorCode = 5602;
        private (uint Type, int X, int Y)? _growUpSentCreate;
        private int _growUpCreateFailures;
        private readonly HashSet<(uint BuildingType, int X, int Y)> _growUpRejectedCoords = new();
        private CityBuildingCatalog? _growUpBuildingCatalog;
        private ScienceCatalog? _growUpScienceCatalog;
        private sealed record GrowUpResourceOperation(
            string RequestId,
            string ActionKey,
            uint BuildingType,
            uint Level,
            string BuildingName,
            IReadOnlyList<GrowUpResourceItemUse> Items,
            int NextItemIndex = 0,
            uint? PendingItemId = null,
            uint PendingItemCount = 0,
            ulong PendingBagCountBefore = 0,
            double PendingSentAt = 0,
            bool ApprovalGranted = false);

        private const int CityUpgradeFunctionClosedErrorCode = 5214;

        private sealed record PendingCityUpgrade(
            uint Type,
            uint Level,
            ulong BuildingInstanceId,
            uint FromLevel,
            uint QueueIndex,
            CityBuildingLevelRule? Rule,
            double SentAt,
            double? AcceptedAt = null);

        private GrowUpResourceOperation? _growUpResourceOperation;
        private string? _growUpDeniedResourceActionKey;

        // Personal research state pushed by MsgGS2CLAllTechNotice (guarded by _growUpLock).
        private readonly Dictionary<uint, uint> _techLevels = new();
        private ResearchWorkInfo? _techWork;
        private bool _techKnown;
        private double _growUpResearchNextAt;
        private int _growUpResearchFailures;
        private uint _growUpResearchSentTech;
        private double _growUpResearchSentAt;
        private ulong _growUpResearchSentSeconds;
        private bool _growUpDealSent;

        // Managed hero EXP feeding state (guarded by _growUpLock).
        private sealed record PendingHeroExpUse(
            ulong HeroId,
            uint ItemId,
            ulong LevelBefore,
            ulong ExpBefore,
            ulong BagCountBefore,
            double SentAt,
            bool UseAcknowledged = false,
            bool HeroUpdateConfirmed = false,
            bool BagDebited = false);

        private double _growUpHeroNextAt;
        private readonly Dictionary<ulong, int> _growUpHeroFailures = new();
        private readonly HashSet<ulong> _growUpHeroNotOwned = new();
        private readonly Dictionary<uint, int> _manualHeroExpUsesPending = new();
        private PendingHeroExpUse? _growUpHeroPending;
        private bool _growUpHeroStateUnknown;
        private bool _growUpHeroBagRefreshSeen;
        private bool _growUpHeroRosterRefreshSeen;

        // ---- Refinery (Smelting Vat, building 1074) -------------------------
        // The server is authoritative: every Query/Plant/Harvest reply carries
        // the whole TroopEquipFarmInfo, and a notice pushes it when it changes.
        // The loop only ever sends one request at a time and waits for its
        // reply (or a timeout) before deciding the next step.
        private readonly object _refineryLock = new();
        private RefineryInfo? _refineryInfo;
        private int _refineryVersion;
        /// <summary>Whether the server has told us this account's city (building presence known).</summary>
        private bool _refineryBuildingKnown;
        /// <summary>Whether the Refinery building (type 1074) stands in the account's city.</summary>
        private bool _refineryBuildingPresent;
        private volatile bool _refineryEnabled;
        private bool _refineryAutoPlant = true;
        private bool _refineryAutoHarvest = true;
        private bool _refineryAutoLevel = true;
        private string? _refineryPendingAction;
        private double _refineryPendingSince;
        private double _refineryNextActionAt;
        private int _refineryFailures;
        private string _refineryLastStatusKey = string.Empty;
        private (uint Level, ulong Exp)? _refineryUplevAttempted;
        private Thread? _refineryWorker;
        private volatile bool _refineryWorkerStop;

        // ---- Auto Farm ------------------------------------------------------
        /// <summary>
        /// The create-march reply code the server sends when it refuses the
        /// formation itself. Verified live: the same node and troops are
        /// accepted with a free main hero and rejected with one that is
        /// already leading another march.
        /// </summary>
        private const int HeroBusyMarchErrorCode = 5017;

        /// <summary>
        /// The create-march reply code the server sends when the slot's
        /// <em>army</em> is still inside its previous march (the hero-busy
        /// check's troop counterpart). Verified live (2026-11-29, the
        /// fullgether capture): the real client re-marches the same node
        /// minutes apart and is accepted every time — the refusal only ever
        /// fired for a dispatch sent while the previous march was still out.
        /// Like 5017 this says nothing about the target node, so the node
        /// must stay a candidate and the slot retries flat.
        /// </summary>
        private const int ArmyBusyMarchErrorCode = 5043;

        /// <summary>
        /// Research ids that gate the steel and oil nodes: the game's
        /// <c>world_resource.RequestScience</c> column is 5001 for every steel
        /// node and 5002 for every oil node (verified against the installed
        /// client's <c>gameconfig_world_resource</c> bundle). The official
        /// client hides/locks those nodes until the technology is researched;
        /// the raw farm must filter them out instead of letting the server
        /// reject the march.
        /// </summary>
        private const uint FarmScienceSteelTechId = 5001;
        private const uint FarmScienceOilTechId = 5002;

        /// <summary>
        /// How long a slot may stay quarantined after a dispatch whose server
        /// outcome is unknown (no create-march reply within 30 s, or no
        /// occupied sighting within the PendingConfirm TTL) while waiting for
        /// conclusive evidence — the adoption path spotting the slot's own
        /// march on a node, or a home/collect report. Once the window passes
        /// with no such evidence, the farm clears the quarantine itself and
        /// probes with a fresh dispatch; the server's busy-army rejections
        /// (5017/5043, with their existing retry ladders) are the guard if
        /// the march turns out to be out after all. The slot therefore
        /// recovers on its own — no reconnect, and no user action — while
        /// every other slot keeps farming throughout.
        /// </summary>
        private static readonly TimeSpan FarmOutcomeUnknownRecoveryWindow = TimeSpan.FromMinutes(1);

        private readonly object _farmLock = new();
        private readonly object _farmDispatchLock = new();
        private readonly FarmNodeCache _farmNodes = new();
        private readonly FarmTargetLedger _farmTargets = new();
        private readonly FarmReplyGate _farmReplyGate = new();
        private readonly FarmMapRefreshTracker _farmMapRefresh = new();
        private readonly AutoResetEvent _farmWake = new(false);
        private AutoFarmPlanPayload? _farmPlan;
        private Thread? _farmWorker;
        private volatile bool _farmWorkerStop = true;

        // ---- Auto Disconnect For Next Farm ----------------------------------
        // When the plan switches it on, the farm worker disconnects the
        // account once every enabled slot's march is gathering with a known
        // finish time, and a delayed phase reconnects shortly before the
        // earliest march is due home. All state below is guarded by _farmLock
        // except the wake event. The generation token distinguishes a live
        // cycle from a cancelled/superseded one (manual disconnect, plan
        // change, removal) so a stale timer can never reconnect the account
        // behind the user's back.
        private bool _farmAutoCyclePending;
        private int _farmAutoCycleGeneration;
        private DateTime? _farmAutoReconnectAtUtc;
        private int _farmAutoReconnectFailures;
        private readonly ManualResetEventSlim _farmAutoCycleWake = new(false);

        /// <summary>Learned march speed in Chebyshev map units per second (outbound trips); 0 = unknown. Guarded by _farmLock.</summary>
        private double _farmMarchSpeed;

        /// <summary>Capture path and custom host of the latest Connect, reused by the auto-reconnect cycle.</summary>
        private string? _lastCapturePath;
        private string? _lastCustomServerHost;
        private ulong _farmPlayerId;
        private ulong _farmRegionId;
        private uint _farmKingdomId;
        private long _farmCastleX;
        private long _farmCastleY;
        private bool _farmHasCastlePosition;
        /// <summary>
        /// Per-slot quarantine after a dispatch with an unknown server
        /// outcome: slot index -> when the outcome became unknown (the
        /// dispatch time, so the recovery window is measured from the
        /// dispatch itself). Guarded by _farmLock. Entries clear themselves
        /// when conclusive evidence arrives (adoption, home/collect report)
        /// or when <see cref="FarmOutcomeUnknownRecoveryWindow"/> passes —
        /// never a fleet-wide stop, and never a reconnect requirement.
        /// </summary>
        private readonly Dictionary<int, DateTime> _farmOutcomeUnknownSinceUtc = new();
        private readonly HashSet<int> _farmRecalledSlots = new();
        /// <summary>Slots whose configured vehicle the server rejected (16605/16620): march without it this session. Guarded by _farmLock.</summary>
        private readonly HashSet<int> _farmVehicleDisabledSlots = new();
        private readonly Dictionary<ulong, (int Slot, DateTime SentAtUtc)> _farmMarchEntities = new();

        /// <summary>
        /// Per-slot "previous march still out" gate: from an accepted dispatch
        /// until the march is seen home (0x2957 home stop or its collect
        /// report), the slot must not dispatch again — the hero/troops are
        /// busy for the whole trip, whatever the node-sync timers believe
        /// (live-verified 2026-12-08: premature node-free verdicts plus a
        /// 15 s walk-home floor re-dispatched busy heroes into error 5017 on
        /// ~30% of attempts). <c>BusyUntilUtc</c> is only the fallback bound
        /// (travel out + gather estimate + travel home + margin) for when
        /// the home evidence is missed; the evidence releases the slot
        /// immediately. Guarded by _farmLock.
        /// </summary>
        private readonly Dictionary<int, (ulong MarchEntityId, ulong NodeEntityId, long X, long Y, DateTime SentAtUtc, DateTime BusyUntilUtc, double GatherSeconds, ulong MarchIndex)>
            _farmMarchBusy = new();

        /// <summary>
        /// Server MarchIndex → farm slot, recorded at dispatch acceptance and
        /// consumed by MarchRemoveNotice (0x2794). It outlives the busy gate
        /// (which the home stop may already have released) so the server's
        /// slot-free signal can still clear the ledger's walk-home hold.
        /// Guarded by _farmLock.
        /// </summary>
        private readonly Dictionary<ulong, int> _farmMarchSlots = new();

        // ---- reward collection (alliance gifts / activities / shop) ----------
        private readonly object _giftStateLock = new();
        private readonly Dictionary<ulong, (uint Type, GuildGiftEntry Entry)> _guildGifts = new();
        private readonly Dictionary<(uint ActivityId, uint SubId), Dictionary<uint, uint>> _activityTasks = new();
        private readonly Dictionary<uint, IReadOnlyList<ActivityTaskEntry>> _mallActivities = new();
        private TaskCompletionSource<GiftCollectOutcome>? _giftCollectTcs;
        private readonly object _giftStepLock = new();
        private TaskCompletionSource<GiftStepReply>? _giftStepPending;
        private Func<GiftStepReply, bool>? _giftStepMatches;
        private volatile bool _giftCollectCancelRequested;
        private readonly object _allianceFortClaimLock = new();
        private TaskCompletionSource<AllianceFortClaimResult>? _allianceFortClaimPending;

        // ---- alliance technology (donation) ------------------------------------
        private readonly object _guildTechLock = new();
        private readonly Dictionary<uint, GuildTechInfoData> _guildTechInfos = new();
        private readonly Dictionary<uint, GuildTechSkillData> _guildTechSkills = new();
        private uint _guildTechRecommendedId;
        private bool _guildTechRecommendedIsSkill;
        private uint _guildTechResearchTechId;
        private uint _guildTechUsingSkillId;
        private long _guildTechSkillEndTime;
        private bool _guildTechSnapshotReceived;
        private GuildTechDonateInfoData? _guildTechDonateInfo;
        private TaskCompletionSource<AllianceTechOutcome>? _allianceTechTcs;
        private readonly object _techStepLock = new();
        private TaskCompletionSource<AllianceTechStepReply>? _techStepPending;
        private Func<AllianceTechStepReply, bool>? _techStepMatches;
        private volatile bool _allianceTechCancelRequested;

        private sealed record AllianceTechStepReply(
            int ErrorCode, GuildTechDonateReplyResult? Donate, GuildTechInfoReplyResult? Info);

        internal sealed class AllianceTechOutcome
        {
            public int Donated { get; set; }
            public int Errors { get; set; }
            public uint LastTechId { get; set; }
            public bool LastIsSkill { get; set; }
            public int ChancesLeft { get; set; }
            public string? Error { get; set; }
            public string? Note { get; set; }
        }

        private sealed record GuildTechSnapshot(
            Dictionary<uint, GuildTechInfoData> Techs,
            Dictionary<uint, GuildTechSkillData> Skills,
            uint RecommendedId,
            bool RecommendedIsSkill,
            uint ResearchTechId,
            uint UsingSkillId,
            long SkillEndTime,
            GuildTechDonateInfoData DonateInfo);

        private enum GiftStepKind
        {
            GiftClaim,
            GiftClaimAll,
            ActivityAll,
            MallFetch
        }

        private sealed record GiftStepReply(
            int ErrorCode, int ClaimedCount, uint ActivityId, uint SubId, uint Type,
            GiftStepKind Kind = GiftStepKind.GiftClaim);

        internal sealed class GiftCollectOutcome
        {
            public int GiftsClaimed { get; set; }
            public int ActivitiesClaimed { get; set; }
            public int MallClaimed { get; set; }
            public int AllianceFortClaims { get; set; }
            public List<ResourceGrant> AllianceFortResources { get; } = [];
            public int Errors { get; set; }
            public string? Error { get; set; }
        }
        private DateTime _farmLastMapRequestUtc = DateTime.MinValue;
        private DateTime _farmLastMapRejectionUtc = DateTime.MinValue;
        private int _farmLastMapError;
        private DateTime _farmLastMapNoticeUtc = DateTime.MinValue;
        private DateTime _farmWaitingMapSinceUtc = DateTime.MinValue;
        private bool _farmMapUnknownReported;
        private DateTime _farmLastNoNodeNoticeUtc = DateTime.MinValue;
        private readonly Dictionary<int, DateTime> _farmLastIssueUtc = new();

        // ---- human simulator ------------------------------------------------
        /// <summary>The shortest pause the human simulator takes after a return.</summary>
        private const int HumanSimWaitMinSeconds = 5;
        /// <summary>The longest pause the human simulator takes after a return.</summary>
        private const int HumanSimWaitMaxSeconds = 30;
        /// <summary>
        /// Per slot: the earliest moment the human simulator allows the next
        /// dispatch. Armed when the march resolves as returned (the node freed,
        /// or the march's own home stop); cleared on the dispatch it gates.
        /// </summary>
        private readonly Dictionary<int, DateTime> _farmHumanSimDispatchAt = new();

        /// <summary>Transports awaiting their replies, in send order, so each reply names its own truck.</summary>
        private readonly object _carriageLock = new();
        private readonly Queue<(ulong Target, uint SubType, ulong Amount, ulong TargetEntity)> _carriagePending = new();
        private ulong _capacityQueryTarget;

        // ---- Bounty turntable (the wheel) -----------------------------------
        private readonly object _spinLock = new();
        private volatile bool _autoSpin;
        private Thread? _spinWorker;
        private volatile bool _spinWorkerStop;
        private TaskCompletionSource<BountyTurntableReply>? _spinPending;
        private uint _turntableActivityId = Protocol.BountyTurntableActivityId;
        private bool _turntableActivityFromServer;
        private string _spinStateName = "off";

        // ---- account totals ------------------------------------------------
        private readonly object _itemLock = new();
        /// <summary>Every stack the bag notice reported, item id to count.</summary>
        private readonly Dictionary<uint, ulong> _bagItems = new();
        private bool _bagKnown;
        private ulong _bountyTickets;
        private ulong _bountyTicketLastReward;
        private bool _bountyTicketKnown;
        /// <summary>
        /// Bumped every time the server states the Bounty Ticket balance. A turn
        /// of the wheel compares it before and after the draw: when it moved,
        /// the server already published the new balance and the client must not
        /// book the cost a second time.
        /// </summary>
        private ulong _ticketSeq;
        private ulong _totalHelps;

        private enum BountyPhase
        {
            Off,
            NeedInfo,
            Ready,
            Registering,
            Pairing,
            InBattle,
            Ended,
            Failed,
            Maintenance
        }

        public Account(string id, Action<string, string?, JsonObject?> emit, Action? onConnected = null)
        {
            Id = id;
            _emit = emit;
            _onConnected = onConnected;
            _cityUpgradeHistory = CityUpgradeHistoryStore.ForAccount(id);
            _worker = new Thread(RunCommands) { IsBackground = true, Name = $"cmd-{id}" };
            _worker.Start();
        }

        private readonly Action? _onConnected;

        public string Id { get; }

        /// <summary>True while this account has a live GameServer session.</summary>
        public bool IsConnected => _game is not null;

        public void Enqueue(BackendCommand command)
        {
            try
            {
                _queue.Add(command);
            }
            catch (ObjectDisposedException)
            {
            }
            catch (InvalidOperationException)
            {
            }
        }

        private void RunCommands()
        {
            try
            {
                foreach (var command in _queue.GetConsumingEnumerable())
                {
                    if (_shutdown)
                        break; // removed account: queued commands must not execute
                    try
                    {
                        // Fast fail for login session rejection during development
                        // throw new LoginSessionRejectedException("CIAO");
                        Execute(command);
                    }
                    catch (Exception exception)
                    {
                    if (command.Action == "auto_reconnect")
{
    command.ReconnectCompletion?.TrySetResult(
        exception is LoginSessionRejectedException
            ? AutoReconnectManager.Outcome.AuthenticationRejected
            : AutoReconnectManager.Outcome.TransientFailure);
}

                        // Only an explicit rejected session requires re-login. Network
                        // failures remain ordinary connection failures.
                        if (command.Action == "connect")
                        {
                            _emit("connection", Id, new JsonObject
                            {
                                ["connected"] = false,
                                ["login_required"] = exception is LoginSessionRejectedException,
                                ["message"] = exception.Message
                            });
                        }
                        _emit("error", Id, new JsonObject { ["message"] = exception.Message + $" during {command.Action}" });
                    }
                }
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private void Execute(BackendCommand command)
        {
            switch (command.Action)
            {
                case "connect":
                    // A manual connect supersedes any pending auto cycle.
                    CancelFarmAutoCycle();
                    Connect(command.CapturePath ?? string.Empty, command.CustomServerHost);
                    break;
                case "disconnect":
                    // A manual disconnect cancels any pending auto-reconnect:
                    // the account must stay offline until the user connects it.
                    CancelFarmAutoCycle();
                    Disconnect();
                    break;
                    case "auto_reconnect":
    if (_shutdown)
    {
        command.ReconnectCompletion?.TrySetResult(
            AutoReconnectManager.Outcome.TransientFailure);
        break;
    }

    if (_game is not null)
    {
        command.ReconnectCompletion?.TrySetResult(
            AutoReconnectManager.Outcome.Connected);
        break;
    }

    Connect(_lastCapturePath ?? string.Empty, _lastCustomServerHost);

    command.ReconnectCompletion?.TrySetResult(
        _game is not null
            ? AutoReconnectManager.Outcome.Connected
            : AutoReconnectManager.Outcome.TransientFailure);
    break;
                case "farm_auto_disconnect":
                    HandleFarmAutoDisconnect(command.AutoCycleGeneration);
                    break;
                case "farm_auto_reconnect":
                    HandleFarmAutoReconnect(command.AutoCycleGeneration);
                    break;
                case "gift_collect":
                    HandleGiftCollect(command.GiftCollectGeneration);
                    break;
                case "alliance_tech_donate":
                    HandleAllianceTechDonate(command.AllianceTechGeneration, command.Count);
                    break;
                case "alliance_auto_help":
                    SetAllianceAutoHelp(command.Enabled);
                    break;
                case "alliance_help_mode":
                    SetAllianceHelpMode(command.Mode);
                    break;
                case "bounty_auto":
                    SetBountyAuto(command.Enabled);
                    break;
                case "bounty_spin":
                    SetAutoSpin(command.Enabled);
                    break;
                case "guild_refresh":
                    RequestGuildState();
                    break;
                case "guild_join":
                    PerformGuildAction("join", command.GuildId, null);
                    break;
                case "guild_join_by_name":
                    PerformGuildAction("join_by_name", null, command.GuildName);
                    break;
                case "guild_leave":
                    PerformGuildAction("leave", null, null);
                    break;
                case "bag_items":
                    EmitBagItems();
                    break;
                case "item_use":
                    UseItem(command.ItemId, command.Count);
                    break;
                case "transport_info":
                    EmitTransportInfo();
                    break;
                case "transport_capacity":
                    RequestTransportCapacity(command.TargetId);
                    break;
                case "transport_send":
                    SendTransport(command.TargetId, command.SubType, command.Amount);
                    break;
                case "city_growth_toggle":
                    ToggleCityGrowth();
                    break;
                case "city_growth_poll":
                    PollCityGrowth();
                    break;
                case "city_growth_stop":
                    StopCityGrowth("City growth stopped by user.", report: true);
                    break;
                case "city_queue_refresh":
                    EmitCityQueueState();
                    RequestCityInfo(force: true);
                    break;
                case "growup_start":
                    StartGrowUp(
                        command.Mode,
                        command.Research ?? false,
                        command.Heroes ?? false,
                        command.UseBagResources ?? false);
                    break;
                case "growup_resource_decision":
                    ResolveGrowUpResourceDecision(command.RequestId, command.Approved ?? false);
                    break;
                case "growup_stop":
                    StopGrowUp("GrowUP stopped by user.", report: true);
                    break;
                case "refinery_query":
                    QueryRefinery(command.Mode);
                    break;
                case "refinery_start":
                    StartRefinery(command.Mode);
                    break;
                case "refinery_stop":
                    StopRefinery("Refinery stopped by user.", report: true);
                    break;
                case "farm_plan":
                    SetAutoFarmPlan(command.FarmPlan);
                    break;
                case "farm_state":
                    EmitAutoFarmState();
                    EmitFarmRoster();
                    break;
                case "account_stats":
                    EmitAccountStats();
                    break;
                case "alliance_tech_status":
                    EmitAllianceTechStatus(refreshMarked: true);
                    break;
                case "farm_recall":
                    RecallFarmMarch(command.SubType.HasValue ? (int)command.SubType.Value : -1);
                    break;
                case "farm_resume":
                    ResumeFarmSlot(command.SubType.HasValue ? (int)command.SubType.Value : -1);
                    break;
                default:
                    throw new ArgumentException("Unknown backend command.");
            }
        }

        /// <summary>
        /// Writes one console line. The level is checked first, so with logging
        /// off no JSON is built and nothing is serialized or sent to the window.
        /// </summary>
        private void Log(string message, string level = "info")
        {
            if (!AppLog.Allows(level))
                return;
            _emit("log", Id, new JsonObject { ["level"] = level, ["message"] = message });
        }

        // ---- alliance membership -------------------------------------------

        private GuildState GetGuildState()
        {
            lock (_guildLock)
            {
                return _guild;
            }
        }

        private void EmitGuildState(GuildState state)
        {
            _emit("guild_state", Id, new JsonObject
            {
                ["known"] = state.Known,
                ["in_guild"] = state.InGuild,
                ["guild_id"] = state.GuildId is null ? null : JsonValue.Create(state.GuildId.Value),
                ["guild_name"] = state.DisplayName,
                ["guild_short_name"] = state.ShortName,
                ["position"] = JsonValue.Create(state.Position),
                ["error_code"] = state.ErrorCode
            });
        }

        /// <summary>
        /// Record a fresh Alliance membership. The game only returns the assist
        /// list while the account is in an Alliance (error 1302 otherwise), and
        /// leaving/joining does not repair an already-broken session. Tracking
        /// the state lets Auto Help pause while guildless and resume the moment
        /// the server confirms a join, without reconnecting the account.
        /// </summary>
        private void SetGuildState(GuildState state, string source)
        {
            if (!state.Known)
                return;

            GuildState previous;
            lock (_guildLock)
            {
                previous = _guild;
                _guild = state;
            }

            var changed = !previous.Known || previous.GuildId != state.GuildId ||
                          !string.Equals(previous.Name, state.Name, StringComparison.Ordinal) ||
                          !string.Equals(previous.ShortName, state.ShortName, StringComparison.Ordinal);
            if (!changed)
                return;
            EmitGuildState(state);

            if (state.InGuild)
            {
                Log($"Alliance state ({source}): {state.DisplayName}" +
                    (state.GuildId is > 0 ? $" (ID {state.GuildId})." : "."));
                lock (_helpLock)
                {
                    _lastListRequest = 0.0;
                    _lastHelpRequest = 0.0;
                    _helpRetryAt = 0.0;
                    _helpRetryCount = 0;
                }

                if (IsHelpEnabled())
                {
                    EmitHelpState("waiting", true);
                    RequestAllianceAssistList(force: true);
                }
            }
            else
            {
                Log("Alliance state: this account is not in an Alliance. " +
                    "Alliance Auto Help will wait until it joins one.", "warn");
                if (IsHelpEnabled())
                    EmitHelpState("no_guild", true);
            }
        }

        private bool IsHelpEnabled()
        {
            lock (_helpLock)
            {
                return _helpEnabled;
            }
        }

        /// <summary>Ask the server for the current Alliance, answered as 0x2741.</summary>
        private void RequestGuildState(bool force = false)
        {
            GameClient? game;
            lock (_guildLock)
            {
                var now = Monotonic.Now;
                if (!force && now - _lastGuildRequest < GuildRefreshInterval)
                    return;
                _lastGuildRequest = now;
                game = _game;
            }

            if (game is null)
                return;
            try
            {
                game.Send(Protocol.BuildGuildBaseInfoRequest());
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or SocketException)
            {
                // The reader reports a real disconnect; a failed refresh is harmless.
            }
        }

        /// <summary>
        /// Synchronous Alliance query used while the connection is still being
        /// established (the reader thread is not running yet, so Recv is safe).
        /// </summary>
        private GuildState? QueryGuildState(GameClient game, double timeout = 3.0)
        {
            try
            {
                game.Send(Protocol.BuildGuildBaseInfoRequest());
                var (body, _) = game.WaitFor(Protocol.GuildBaseInfoReply, timeout);
                return Protocol.ParseGuildBaseInfoReply(body);
            }
            catch (Exception exception) when (exception is TimeoutException or ProtocolError or IOException
                                               or SocketException or ObjectDisposedException)
            {
                return null;
            }
        }

        private void ScheduleGuildRefresh(double seconds = 1.5)
        {
            var game = _game;
            if (game is null)
                return;
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(seconds));
                if (!ReferenceEquals(_game, game))
                    return;
                try
                {
                    game.Send(Protocol.BuildGuildBaseInfoRequest());
                }
                catch (Exception exception) when (exception is IOException or ObjectDisposedException
                                                   or SocketException)
                {
                }
            });
        }

        private void StoreHeroes(List<HeroRecord> heroes, bool replaceAll = false)
        {
            if (heroes.Count == 0 && !replaceAll)
                return;
            HeroRecord[] roster;
            lock (_bountyLock)
            {
                if (replaceAll)
                {
                    _heroes.Clear();
                    _heroRosterKnown = true;
                }
                foreach (var hero in heroes)
                {
                    var index = _heroes.FindIndex(existing => existing.Id == hero.Id);
                    if (index >= 0)
                        _heroes[index] = hero;
                    else
                        _heroes.Add(hero);
                }

                roster = _heroes.ToArray();
            }

            // The Auto Farm panel lists exactly these heroes.
            var rows = new JsonArray();
            foreach (var hero in roster)
            {
                rows.Add(new JsonObject
                {
                    ["id"] = JsonValue.Create(hero.Id),
                    ["level"] = JsonValue.Create(hero.Level),
                    ["star"] = JsonValue.Create(hero.Star),
                    ["exp"] = JsonValue.Create(hero.Exp),
                    ["create_time"] = JsonValue.Create(hero.CreateTime),
                    ["awakened"] = hero.Awakened
                });
            }

            _emit("heroes", Id, new JsonObject { ["heroes"] = rows });
            if (replaceAll)
                MarkGrowUpHeroRosterRefresh();
        }

        private void StoreTroops(List<TroopRecord> troops)
        {
            if (troops.Count == 0)
                return;
            TroopRecord[] roster;
            lock (_bountyLock)
            {
                foreach (var troop in troops)
                {
                    var index = _troops.FindIndex(existing => existing.Id == troop.Id);
                    if (index >= 0)
                        _troops[index] = troop;
                    else
                        _troops.Add(troop);
                }

                roster = _troops.ToArray();
            }

            // The Auto Farm panel lists exactly these stacks, vehicles included.
            var rows = new JsonArray();
            foreach (var troop in roster)
            {
                if (troop.Count == 0)
                    continue;
                rows.Add(new JsonObject
                {
                    ["id"] = JsonValue.Create(troop.Id),
                    ["count"] = JsonValue.Create(troop.Count)
                });
            }

            _emit("army", Id, new JsonObject { ["troops"] = rows });
        }

        /// <summary>
        /// Replace the owned special-vehicle list with the latest
        /// CarportVehicleBaseNotice snapshot (the server pushes the whole
        /// list; an empty list means the Custom Hub grants nothing here).
        /// </summary>
        private void StoreSpecialVehicles(List<SpecialVehicleRecord> vehicles)
        {
            uint[] ids;
            lock (_bountyLock)
            {
                _specialVehicles.Clear();
                _specialVehicles.AddRange(vehicles.Select(vehicle => vehicle.VehicleId));
                _specialVehiclesKnown = true;
                ids = _specialVehicles.ToArray();
            }

            var rows = new JsonArray();
            foreach (var id in ids)
                rows.Add(JsonValue.Create(id));

            _emit("special_vehicles", Id, new JsonObject { ["vehicles"] = rows, ["known"] = true });
            _farmWake.Set();
        }

        // ---- Bounty Tickets (the Bounty Ground payout) ----------------------

        /// <summary>
        /// The full item list that arrives at login. The Bounty Ticket entry in
        /// it is the balance the card shows on the coin.
        /// </summary>
        private void StoreItems(List<ItemRecord> items)
        {
            ulong tickets = 0;
            foreach (var item in items)
            {
                if (item.Id == Protocol.BountyTicketItemId)
                    tickets = item.Count;
            }

            bool hadBalance;
            bool rewardPaid;
            lock (_itemLock)
            {
                _bagItems.Clear();
                foreach (var item in items)
                    _bagItems[item.Id] = item.Count;
                _bagKnown = true;

                hadBalance = _bountyTicketKnown;
                rewardPaid = hadBalance && tickets > _bountyTickets;
                // A balance that did not grow is not a payout, so the green +N
                // badge of the last match has to go with it.
                _bountyTicketLastReward = rewardPaid ? tickets - _bountyTickets : 0;

                _bountyTickets = tickets;
                _bountyTicketKnown = true;
                _ticketSeq++;
            }

            EmitBountyTickets(rewardPaid ? "reward" : hadBalance ? "update" : "login");
            EmitBagItems();
            MarkGrowUpHeroBagRefresh();
        }

        /// <summary>
        /// One Bounty Ticket stack changed. Every Bounty Ground match pays these
        /// by placement (the weakest finish still pays one), so a growth here is
        /// the reward of the match that just ended.
        /// </summary>
        private void StoreItemUpdate(ItemRecord item)
        {
            lock (_itemLock)
            {
                if (item.Count == 0)
                    _bagItems.Remove(item.Id);
                else
                    _bagItems[item.Id] = item.Count;
            }

            EmitBagItem(item.Id, item.Count);

            if (item.Id != Protocol.BountyTicketItemId)
                return;

            bool hadBalance;
            bool rewardPaid;
            lock (_itemLock)
            {
                hadBalance = _bountyTicketKnown;
                rewardPaid = hadBalance && item.Count > _bountyTickets;
                // Spent tickets (or any balance that did not grow) mean the
                // last payout badge is no longer the reward of this turn.
                _bountyTicketLastReward = rewardPaid ? item.Count - _bountyTickets : 0;

                _bountyTickets = item.Count;
                _bountyTicketKnown = true;
                _ticketSeq++;
            }

            EmitBountyTickets(rewardPaid ? "reward" : "update");
        }

        /// <summary>The whole bag, asked for when a bag form opens.</summary>
        private void EmitBagItems()
        {
            bool known;
            KeyValuePair<uint, ulong>[] items;
            lock (_itemLock)
            {
                known = _bagKnown;
                items = _bagItems.ToArray();
            }

            var array = new JsonArray();
            Array.Sort(items, (left, right) => left.Key.CompareTo(right.Key));
            foreach (var (id, count) in items)
            {
                array.Add(new JsonObject
                {
                    ["id"] = id,
                    ["count"] = JsonValue.Create(count)
                });
            }

            _emit("bag_items", Id, new JsonObject
            {
                ["known"] = known,
                ["items"] = array
            });
        }

        /// <summary>One stack changed: the bag form updates its tile in place.</summary>
        private void EmitBagItem(uint id, ulong count)
        {
            _emit("bag_item", Id, new JsonObject
            {
                ["id"] = id,
                ["count"] = JsonValue.Create(count)
            });
        }

        /// <summary>
        /// Use a stack from the bag. The bag form only offers the four resource
        /// families (food, wood, steel, oil), whose use needs no target: the
        /// server moves the resources into the city and answers 0x2782.
        /// </summary>
        private void UseItem(uint? itemId, uint? count)
        {
            if (itemId is null or 0)
            {
                EmitItemUseFailure(0, 0, "Choose an item from the bag first.");
                return;
            }

            bool growUpHandlingBag;
            lock (_growUpLock)
                growUpHandlingBag = _growUpResourceOperation is not null;
            if (growUpHandlingBag)
            {
                EmitItemUseFailure(itemId.Value, 0,
                    "GrowUP is handling a resource-pack request; try again when it finishes.");
                return;
            }

            var game = _game;
            if (game is null)
            {
                EmitItemUseFailure(itemId.Value, 0, "Connect this account before using an item.");
                return;
            }

            ulong? available;
            bool known;
            lock (_itemLock)
            {
                known = _bagKnown;
                available = _bagItems.TryGetValue(itemId.Value, out var stored) ? stored : null;
            }

            if (known && available is null)
            {
                EmitItemUseFailure(itemId.Value, 0, "That stack is no longer in the bag of this account.");
                return;
            }

            var requested = count is null or 0 ? 1u : count.Value;
            if (available is { } inBag && requested > inBag)
                requested = inBag == 0 ? 0 : (uint)Math.Min(inBag, uint.MaxValue);
            if (requested == 0)
            {
                EmitItemUseFailure(itemId.Value, 0, "That stack is empty.");
                return;
            }

            var isHeroExpManual = ItemCatalog.Find(itemId.Value) is { HeroExp: > 0 };
            if (isHeroExpManual)
            {
                bool growUpManagingHeroes;
                lock (_growUpLock)
                {
                    growUpManagingHeroes = _growUpHeroesEnabled || _growUpHeroPending is not null;
                    if (!growUpManagingHeroes)
                        _manualHeroExpUsesPending[itemId.Value] =
                            _manualHeroExpUsesPending.GetValueOrDefault(itemId.Value) + 1;
                }

                if (growUpManagingHeroes)
                {
                    EmitItemUseFailure(itemId.Value, 0,
                        "GrowUP is managing hero EXP manuals; stop its hero target before using one manually.");
                    return;
                }
            }

            try
            {
                game.Send(Protocol.BuildItemUseRequest(itemId.Value, requested));
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException
                                               or SocketException or InvalidOperationException)
            {
                if (isHeroExpManual)
                    CompleteManualHeroExpUse(itemId.Value);
                EmitItemUseFailure(itemId.Value, requested, $"The bag request could not be sent: {exception.Message}");
                return;
            }

            Log($"Using {requested:N0} × item {itemId.Value} from the bag.");
        }

        private void EmitItemUseFailure(uint id, uint count, string message)
        {
            _emit("item_use_result", Id, new JsonObject
            {
                ["id"] = id,
                ["count"] = count,
                ["success"] = false,
                ["error_code"] = -1,
                ["message"] = message
            });
            Log(message, "warn");
        }

        private void HandleItemUseReply(byte[] body)
        {
            ItemUseResult result;
            try
            {
                result = Protocol.ParseItemUseReply(body);
            }
            catch (ProtocolError exception)
            {
                Log($"Could not decode the bag reply: {exception.Message}", "warn");
                return;
            }

            if (ItemCatalog.Find(result.Id) is { HeroExp: > 0 })
            {
                CompleteManualHeroExpUse(result.Id);
                HandleGrowUpHeroItemUseReply(result);
            }

            if (ItemCatalog.Find(result.Id) is { HeroExp: > 0 } manual)
            {
                var rewardText = string.Join(", ", result.Rewards.Select(reward =>
                    $"type {reward.ResType}/{reward.SubType} +{reward.Value:N0}"));
                Log($"ItemUse reply for {manual.Name}: success={result.Success} error={result.ErrorCode} " +
                    $"rewards=[{rewardText}].", "debug");
            }

            var rewards = new JsonArray();
            foreach (var reward in result.Rewards)
            {
                rewards.Add(new JsonObject
                {
                    ["res_type"] = reward.ResType,
                    ["sub_type"] = reward.SubType,
                    ["value"] = JsonValue.Create(reward.Value)
                });
            }

            _emit("item_use_result", Id, new JsonObject
            {
                ["id"] = result.Id,
                ["count"] = result.Count,
                ["success"] = result.Success,
                ["error_code"] = result.ErrorCode,
                ["rewards"] = rewards
            });

            if (!result.Success)
            {
                HandleGrowUpResourceItemUseReply(result);
                return;
            }

            // A resource pack puts its contents into the city; the reply says
            // how much, so book that at once instead of waiting for a base
            // notice that the server does not push.
            PlayerBaseInfo? updated = null;
            lock (_playerLock)
            {
                if (_playerBase is { } info)
                {
                    var before = info;
                    foreach (var reward in result.Rewards)
                    {
                        if (reward.ResType != Protocol.BasicResourceType)
                            continue;
                        info = ShiftResource(info, reward.SubType,
                            reward.Value > (ulong)long.MaxValue ? long.MaxValue : (long)reward.Value);
                    }

                    if (!ReferenceEquals(info, before))
                    {
                        updated = info;
                        _playerBase = updated;
                    }
                }
            }

            PublishCityResources(updated);
            HandleGrowUpResourceItemUseReply(result);

            // The window writes the outcome line; the frame itself is enough here.
        }

        private void CompleteManualHeroExpUse(uint itemId)
        {
            lock (_growUpLock)
            {
                var pending = _manualHeroExpUsesPending.GetValueOrDefault(itemId);
                if (pending <= 1)
                    _manualHeroExpUsesPending.Remove(itemId);
                else
                    _manualHeroExpUsesPending[itemId] = pending - 1;
            }
        }

        private void HandleGrowUpHeroItemUseReply(ItemUseResult result)
        {
            PendingHeroExpUse? pending;
            int failures = 0;
            var shouldPause = false;
            var heroNotOwned = false;
            var completed = false;
            var shouldDebitBag = false;
            lock (_growUpLock)
            {
                pending = _growUpHeroPending;
                if (pending is null || pending.ItemId != result.Id)
                    return;

                if (!result.Success)
                {
                    _growUpHeroPending = null;
                    if (result.ErrorCode == HeroNotOwnedErrorCode)
                    {
                        _growUpHeroNotOwned.Add(pending.HeroId);
                        _growUpHeroFailures.Remove(pending.HeroId);
                        heroNotOwned = true;
                    }
                    else
                    {
                        failures = _growUpHeroFailures.GetValueOrDefault(pending.HeroId) + 1;
                        _growUpHeroFailures[pending.HeroId] = failures;
                        shouldPause = failures >= 3;
                    }
                }
                else
                {
                    shouldDebitBag = !pending.BagDebited;
                    pending = pending with
                    {
                        UseAcknowledged = true,
                        BagDebited = true
                    };
                    completed = GrowUpHeroPlanner.IsConfirmed(
                        pending.UseAcknowledged, pending.HeroUpdateConfirmed);
                    if (completed)
                    {
                        _growUpHeroPending = null;
                        _growUpHeroFailures.Remove(pending.HeroId);
                    }
                    else
                    {
                        _growUpHeroPending = pending;
                    }
                }
            }

            if (!result.Success)
            {
                var heroName = GrowUpHeroName(pending.HeroId);
                if (heroNotOwned)
                {
                    var message = $"The server says {heroName} has not been acquired; " +
                                  "GrowUP will skip this hero and continue with the rest of the roster.";
                    Log(message, "warn");
                    EmitGrowUpState(true, "waiting_heroes", message, heroName: heroName);
                    ScheduleGrowUpHero(1);
                }
                else
                {
                    Log($"The server refused the EXP manual for {heroName} " +
                        $"(error {result.ErrorCode}, attempt {failures}/3).", "warn");
                    if (shouldPause)
                    {
                        PauseGrowUpTarget(
                            () => _growUpHeroesEnabled = false,
                            $"The server refused three EXP manuals for {heroName} (last error {result.ErrorCode}); " +
                            "hero upgrades were paused instead of treating the hero as capped.",
                            "error");
                    }
                    else
                    {
                        ScheduleGrowUpHero(Math.Min(30, 2 * (1 << (failures - 1))));
                    }
                }

                return;
            }

            var consumed = result.Count == 0 ? 1u : result.Count;
            var bagCountChanged = false;
            ulong updatedBagCount = 0;
            if (shouldDebitBag)
            {
                lock (_itemLock)
                {
                    var currentCount = _bagItems.GetValueOrDefault(result.Id);
                    if (GrowUpHeroPlanner.ReconcileBagCount(
                            currentCount, pending.BagCountBefore, consumed) is { } reconciledCount)
                    {
                        updatedBagCount = reconciledCount;
                        if (updatedBagCount == 0)
                            _bagItems.Remove(result.Id);
                        else
                            _bagItems[result.Id] = updatedBagCount;
                        bagCountChanged = true;
                    }
                }
            }
            if (bagCountChanged)
                EmitBagItem(result.Id, updatedBagCount);

            if (result.Count > 1)
            {
                lock (_growUpLock)
                {
                    if (_growUpHeroPending?.ItemId == result.Id)
                        _growUpHeroPending = null;
                }

                MarkGrowUpHeroStateUnknown();
                PauseGrowUpTarget(
                    () => _growUpHeroesEnabled = false,
                    $"The server reported using {result.Count} EXP manuals when GrowUP requested one; " +
                    "hero upgrades were paused because the item count is ambiguous.",
                    "error");
                return;
            }

            if (completed)
            {
                Log($"The server accepted the EXP manual for {GrowUpHeroName(pending.HeroId)}; " +
                    "the hero update was confirmed.");
                ScheduleGrowUpHero(1);
            }
            else
            {
                Log($"The server accepted the EXP manual for {GrowUpHeroName(pending.HeroId)}; " +
                    "waiting for the hero update.");
            }
        }

        private void EmitBountyTickets(string reason)
        {
            ulong total;
            ulong lastReward;
            bool known;
            lock (_itemLock)
            {
                total = _bountyTickets;
                lastReward = _bountyTicketLastReward;
                known = _bountyTicketKnown;
            }

            if (!known)
                return;

            _emit("bounty_tickets", Id, new JsonObject
            {
                ["item_id"] = Protocol.BountyTicketItemId,
                ["tickets"] = JsonValue.Create(total),
                ["last_reward"] = JsonValue.Create(lastReward),
                ["known"] = true
            });

            if (reason == "reward")
                Log($"Bounty Ticket reward: +{lastReward:N0} (balance {total:N0}).");
            else if (reason == "login")
                Log($"Bounty Tickets: {total:N0}.");
        }

        // ---- account identity and bag resources -----------------------------

        /// <summary>
        /// The account's own base notice: name, Might (the message calls it
        /// Power) and the four bag resources. The card shows them, and the bag
        /// form reads the same numbers.
        /// </summary>
        private void StorePlayerBase(PlayerBaseInfo info)
        {
            lock (_playerLock)
            {
                _playerBase = info;
            }

            _stats.NotePlayerBase(info, DateTime.UtcNow);

            EmitPlayerBase(info);
            // The Trading Post form shows the same four numbers, so it has to
            // hear about a new base notice too.
            EmitTransportInfo();
            Log($"Account {info.Name} · Might {info.Might:N0} · bag: food {info.Food:N0}, " +
                $"wood {info.Wood:N0}, steel {info.Steel:N0}, oil {info.Oil:N0}.");
        }

        /// <summary>One resource of the base notice, moved by <paramref name="delta"/>.</summary>
        private static PlayerBaseInfo ShiftResource(PlayerBaseInfo info, uint subType, long delta)
        {
            static ulong Shift(ulong value, long delta)
            {
                if (delta >= 0)
                {
                    var gained = (ulong)delta;
                    return value > ulong.MaxValue - gained ? ulong.MaxValue : value + gained;
                }

                var lost = (ulong)(-delta);
                return value > lost ? value - lost : 0;
            }

            if (subType == Protocol.FoodSubType)
                return info with { Food = Shift(info.Food, delta) };
            if (subType == Protocol.WoodSubType)
                return info with { Wood = Shift(info.Wood, delta) };
            if (subType == Protocol.SteelSubType)
                return info with { Steel = Shift(info.Steel, delta) };
            if (subType == Protocol.OilSubType)
                return info with { Oil = Shift(info.Oil, delta) };
            return info;
        }

        /// <summary>
        /// Show a resource change of the city at once: the card reads
        /// player_base and the Trading Post form reads transport_info. The game
        /// pushes no "resources changed" notice, so this is what keeps the four
        /// numbers exact after a transport or a bag use; the next
        /// PlayerBaseNotice is still the final word.
        /// </summary>
        private void PublishCityResources(PlayerBaseInfo? updated)
        {
            if (updated is null)
                return;
            EmitPlayerBase(updated);
            EmitTransportInfo();
        }

        /// <summary>Move one resource of the city and publish the new numbers.</summary>
        private void ChangeCityResources(uint subType, long delta)
        {
            if (delta == 0)
                return;

            PlayerBaseInfo? updated = null;
            lock (_playerLock)
            {
                if (_playerBase is { } info)
                {
                    updated = ShiftResource(info, subType, delta);
                    _playerBase = updated;
                }
            }

            PublishCityResources(updated);
        }

        /// <summary>
        /// One returning gathering march: the server mails a
        /// <c>ReportCollectContent</c> with what the march brought home. The
        /// bag numbers on the card are credited at once (the server pushes no
        /// new base notice for this), and the gather is booked into the
        /// session statistics behind the 📊 form.
        /// </summary>
        private void HandleCollectReportMail(byte[] body)
        {
            CollectReportInfo? report;
            try
            {
                report = Protocol.ParseCollectReportMail(body);
            }
            catch (ProtocolError)
            {
                return;
            }

            if (report is null)
                return; // some other mail

            var basic = report.Rewards
                .Where(reward => reward.ResType == Protocol.BasicResourceType && reward.Value > 0)
                .ToList();
            if (basic.Count == 0)
                return;

            PlayerBaseInfo? updated = null;
            lock (_playerLock)
            {
                if (_playerBase is { } info)
                {
                    var before = info;
                    foreach (var reward in basic)
                    {
                        info = ShiftResource(info, reward.SubType,
                            reward.Value > (ulong)long.MaxValue ? long.MaxValue : (long)reward.Value);
                    }

                    if (!ReferenceEquals(info, before))
                    {
                        updated = info;
                        _playerBase = updated;
                    }
                }
            }

            PublishCityResources(updated);

            var slotIndex = -1;
            lock (_farmLock)
            {
                var machine = _farmTargets.Targets.FirstOrDefault(target =>
                    target.Target.HasPosition && target.Target.X == report.X && target.Target.Y == report.Y);
                if (machine is not null)
                    slotIndex = machine.Slot.Index;

                // The collect report is conclusive home evidence for the
                // march that gathered at this position: release its slot's
                // busy gate even when the target machine already resolved.
                var busySlot = _farmMarchBusy
                    .Where(pair => pair.Value.X == report.X && pair.Value.Y == report.Y)
                    .OrderBy(pair => pair.Value.SentAtUtc)
                    .Select(pair => (int?)pair.Key)
                    .FirstOrDefault();
                if (busySlot is { } releasedSlot)
                {
                    _farmMarchBusy.Remove(releasedSlot);
                    // A collect report from this slot's node is conclusive
                    // home evidence too — clear any unknown-outcome
                    // quarantine so the slot resumes farming on its own.
                    ClearFarmOutcomeUnknownLocked(releasedSlot);
                    if (slotIndex < 0)
                        slotIndex = releasedSlot;
                }
            }

            _stats.NoteGatherMarch(basic, report.X, report.Y, slotIndex, DateTime.UtcNow);
            var parts = basic.Select(reward =>
                $"+{reward.Value:N0} {ResourceName(reward.SubType)}");
            Log($"March collect report: {string.Join(", ", parts)}" +
                (slotIndex >= 0 ? $" (Auto Farm slot {slotIndex + 1})." : "."));
        }

        private static string ResourceName(uint subType)
        {
            if (subType == Protocol.FoodSubType) return "Food";
            if (subType == Protocol.WoodSubType) return "Wood";
            if (subType == Protocol.SteelSubType) return "Steel";
            if (subType == Protocol.OilSubType) return "Oil";
            return $"subtype {subType}";
        }

        /// <summary>Answer one <c>account_stats</c> command (the 📊 form).</summary>
        private void EmitAccountStats()
        {
            PlayerBaseInfo? current;
            lock (_playerLock)
                current = _playerBase;

            var stats = _stats.Snapshot(DateTime.UtcNow);
            var gathers = new JsonArray();
            foreach (var gather in stats.RecentGathers)
            {
                gathers.Add(new JsonObject
                {
                    ["t"] = gather.AtUtc.ToString("o", CultureInfo.InvariantCulture),
                    ["sub_type"] = gather.SubType,
                    ["amount"] = gather.Amount,
                    ["x"] = gather.X,
                    ["y"] = gather.Y,
                    ["slot"] = gather.SlotIndex
                });
            }

            var powerSamples = new JsonArray();
            foreach (var sample in stats.PowerSamples)
            {
                powerSamples.Add(new JsonObject
                {
                    ["t"] = sample.AtUtc.ToString("o", CultureInfo.InvariantCulture),
                    ["might"] = sample.Might,
                    ["delta"] = sample.Delta
                });
            }

            var upgrades = new JsonArray();
            foreach (var upgrade in stats.Upgrades)
            {
                upgrades.Add(new JsonObject
                {
                    ["t"] = upgrade.AtUtc.ToString("o", CultureInfo.InvariantCulture),
                    ["building_type"] = upgrade.BuildingType,
                    ["building_name"] = upgrade.BuildingName,
                    ["from_level"] = upgrade.FromLevel,
                    ["level"] = upgrade.Level
                });
            }

            var cityUpgradeHistory = new JsonArray();
            var cityUpgradeHistoryKnown = true;
            try
            {
                foreach (var upgrade in _cityUpgradeHistory.Snapshot())
                {
                    var resources = new JsonArray();
                    foreach (var resource in upgrade.Resources)
                    {
                        resources.Add(new JsonObject
                        {
                            ["type"] = resource.Type,
                            ["id"] = resource.Id,
                            ["name"] = resource.Name,
                            ["amount"] = JsonValue.Create(resource.Amount)
                        });
                    }

                    cityUpgradeHistory.Add(new JsonObject
                    {
                        ["t"] = upgrade.AtUtc.ToString("o", CultureInfo.InvariantCulture),
                        ["building_instance_id"] = JsonValue.Create(upgrade.BuildingInstanceId),
                        ["building_type"] = upgrade.BuildingType,
                        ["building_name"] = upgrade.BuildingName,
                        ["from_level"] = upgrade.FromLevel,
                        ["level"] = upgrade.Level,
                        ["cost_known"] = upgrade.CostKnown,
                        ["cost_source"] = upgrade.CostSource,
                        ["resources"] = resources
                    });
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                               InvalidDataException or JsonException)
            {
                cityUpgradeHistoryKnown = false;
                Log($"Could not load saved city upgrade history: {exception.Message}", "warn");
            }

            var researchUpgrades = new JsonArray();
            foreach (var upgrade in stats.ResearchUpgrades)
            {
                researchUpgrades.Add(new JsonObject
                {
                    ["t"] = upgrade.AtUtc.ToString("o", CultureInfo.InvariantCulture),
                    ["tech_id"] = upgrade.TechId,
                    ["tech_name"] = upgrade.TechName,
                    ["from_level"] = upgrade.FromLevel,
                    ["level"] = upgrade.Level
                });
            }

            var heroUpgrades = new JsonArray();
            foreach (var upgrade in stats.HeroUpgrades)
            {
                heroUpgrades.Add(new JsonObject
                {
                    ["t"] = upgrade.AtUtc.ToString("o", CultureInfo.InvariantCulture),
                    ["hero_id"] = JsonValue.Create(upgrade.HeroId),
                    ["hero_name"] = upgrade.HeroName,
                    ["from_level"] = upgrade.FromLevel,
                    ["level"] = upgrade.Level
                });
            }

            var allianceFortTotals = new JsonArray();
            foreach (var resource in stats.AllianceFortTotals)
            {
                allianceFortTotals.Add(new JsonObject
                {
                    ["res_type"] = resource.ResType,
                    ["sub_type"] = resource.SubType,
                    ["amount"] = resource.Value
                });
            }

            var allianceFortClaims = new JsonArray();
            foreach (var claim in stats.RecentAllianceFortClaims)
            {
                var resources = new JsonArray();
                foreach (var resource in claim.Resources)
                {
                    resources.Add(new JsonObject
                    {
                        ["res_type"] = resource.ResType,
                        ["sub_type"] = resource.SubType,
                        ["amount"] = resource.Value
                    });
                }

                allianceFortClaims.Add(new JsonObject
                {
                    ["t"] = claim.AtUtc.ToString("o", CultureInfo.InvariantCulture),
                    ["resources"] = resources
                });
            }

            var allianceTechDonations = BuildAllianceTechDonationsJson(stats.AllianceTechDonations);

            _emit("account_stats", Id, new JsonObject
            {
                ["known"] = stats.HasBaseline,
                ["connected_since"] = stats.ConnectedAtUtc?.ToString("o", CultureInfo.InvariantCulture),
                ["duration_seconds"] = stats.DurationSeconds,
                ["baseline_might"] = stats.BaselineMight,
                ["baseline_food"] = stats.BaselineFood,
                ["baseline_wood"] = stats.BaselineWood,
                ["baseline_steel"] = stats.BaselineSteel,
                ["baseline_oil"] = stats.BaselineOil,
                ["current_might"] = current?.Might ?? stats.BaselineMight,
                ["current_food"] = current?.Food ?? stats.BaselineFood,
                ["current_wood"] = current?.Wood ?? stats.BaselineWood,
                ["current_steel"] = current?.Steel ?? stats.BaselineSteel,
                ["current_oil"] = current?.Oil ?? stats.BaselineOil,
                ["gathered_food"] = stats.GatheredFood,
                ["gathered_wood"] = stats.GatheredWood,
                ["gathered_steel"] = stats.GatheredSteel,
                ["gathered_oil"] = stats.GatheredOil,
                ["gather_marches"] = stats.GatherMarches,
                ["recent_gathers"] = gathers,
                ["power_samples"] = powerSamples,
                ["upgrades"] = upgrades,
                ["city_upgrade_history_known"] = cityUpgradeHistoryKnown,
                ["city_upgrade_history"] = cityUpgradeHistory,
                ["research_upgrades"] = researchUpgrades,
                ["hero_upgrades"] = heroUpgrades,
                ["alliance_fort_claim_count"] = stats.AllianceFortClaimCount,
                ["alliance_fort_resources"] = allianceFortTotals,
                ["alliance_fort_claims"] = allianceFortClaims,
                ["alliance_tech_donations"] = allianceTechDonations
            });
        }

        private static JsonArray BuildAllianceTechDonationsJson(
            IReadOnlyList<AllianceTechDonationRecord> donations)
        {
            var result = new JsonArray();
            foreach (var donation in donations)
            {
                result.Add(new JsonObject
                {
                    ["t"] = donation.AtUtc.ToString("o", CultureInfo.InvariantCulture),
                    ["tech_id"] = donation.TechId,
                    ["tech_name"] = donation.TechName,
                    ["level"] = donation.Level,
                    ["is_skill"] = donation.IsSkill,
                    ["count"] = donation.Count
                });
            }

            return result;
        }

        private void EmitPlayerBase(PlayerBaseInfo? info)
        {
            _emit("player_base", Id, new JsonObject
            {
                ["known"] = info is not null,
                ["player_id"] = info is null ? null : JsonValue.Create(info.PlayerId),
                ["name"] = info?.Name ?? string.Empty,
                ["level"] = info is null ? null : JsonValue.Create(info.Level),
                ["might"] = info is null ? null : JsonValue.Create(info.Might),
                ["food"] = info is null ? null : JsonValue.Create(info.Food),
                ["wood"] = info is null ? null : JsonValue.Create(info.Wood),
                ["steel"] = info is null ? null : JsonValue.Create(info.Steel),
                ["oil"] = info is null ? null : JsonValue.Create(info.Oil)
            });
        }

        // ---- Trading Post (sending resources to another Commander) ----------

        /// <summary>
        /// Asks the server for this account's own city, which is where the
        /// Trading Post level comes from. The game sends the reply as a notice
        /// (0x272C), so nothing waits for it here.
        /// </summary>
        private bool RequestCityInfo(bool force = false)
        {
            var game = _game;
            if (game is null)
                return false;
            if (!force && _cityInfoRequested)
                return true;

            try
            {
                game.Send(Protocol.BuildCityInfoRequest());
                // Only a successful send may suppress later requests.
                _cityInfoRequested = true;
                return true;
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException
                                               or SocketException or InvalidOperationException)
            {
                _cityInfoRequested = false;
                Log($"Could not ask for the city of this account: {exception.Message}", "warn");
                return false;
            }
        }

        /// <summary>
        /// The whole Trading Post picture of this account: its level and the
        /// limits of that level, the four city resources, and every castle the
        /// session has loaded so the form can offer a receiver.
        /// </summary>
        /// <summary>
        /// The castle roster of the loaded view (0x298D). Its entity ids are what
        /// a transport truck is addressed to, so the form can only send to a
        /// Commander it has already seen on the map.
        /// </summary>
        private void HandleSyncEntities(byte[] body)
        {
            IReadOnlyList<WorldCastle> castles = Array.Empty<WorldCastle>();
            try
            {
                castles = Protocol.ParseSyncEntitiesNotice(body);
            }
            catch (ProtocolError exception)
            {
                Log($"Could not decode the castle roster: {exception.Message}", "warn");
            }

            IReadOnlyList<WorldEntity> entities = Array.Empty<WorldEntity>();
            try
            {
                // The same notice carries every map object with its position in
                // component 1, so log what the view really holds.
                entities = Protocol.ParseWorldEntities(body);
                if (entities.Count > 1)
                {
                    var kinds = entities.GroupBy(entity => entity.Kind)
                        .Select(group => $"{group.Key}x{group.Count()}")
                        .Take(8);
                    Log($"Map view: {entities.Count} entities ({string.Join(", ", kinds)}).", "debug");
                }
            }
            catch (ProtocolError exception)
            {
                Log($"Could not decode the world entities: {exception.Message}", "debug");
            }

            lock (_farmLock)
            {
                var now = DateTime.UtcNow;
                foreach (var entity in entities)
                {
                    if (entity.Kind == Protocol.CollectEntityKind)
                        _farmNodes.InsertOrMerge(entity, now);

                    if (entity.Kind == Protocol.CastleEntityKind &&
                        entity.PlayerId == _farmPlayerId &&
                        entity.HasPosition)
                    {
                        _farmCastleX = entity.X;
                        _farmCastleY = entity.Y;
                        _farmHasCastlePosition = true;
                    }
                }

                // Nodes deplete and despawn; anything not refreshed within the
                // TTL is dropped so it can be rediscovered as free.
                _farmNodes.EvictStale(now);
            }

            if (entities.Count > 0)
                _farmWake.Set();

            if (castles.Count == 0)
                return;

            lock (_transportLock)
            {
                foreach (var castle in castles)
                    _castles[castle.PlayerId] = castle;
            }

            EmitTransportInfo();
        }

        private void HandleIntoRegionNotice(byte[] body)
        {
            var regionId = Protocol.ParseRegionId(body);
            if (regionId == 0)
                return;
            lock (_farmLock)
                _farmRegionId = regionId;
            _farmWake.Set();
        }

        /// <summary>
        /// A 0x2798 reply always finishes a map refresh: field 99 decides whether
        /// it succeeded. A non-zero error keeps the old map — the caller must not
        /// dispatch on stale data and must retry with backoff.
        /// </summary>
        private void HandleViewMapReply(byte[] body)
        {
            ViewMapReply reply;
            try
            {
                reply = Protocol.ParseViewMapReply(body);
            }
            catch (ProtocolError exception)
            {
                Log($"Could not decode the map reply: {exception.Message}", "warn");
                _farmMapRefresh.NoteReply(success: false, errorCode: -1);
                return;
            }

            _farmMapRefresh.NoteReply(reply.Success, reply.ErrorCode);
            if (reply.Success)
                lock (_farmLock)
                    _farmNodes.EvictStale(DateTime.UtcNow);
            else
                Log($"The server rejected the map refresh (error {reply.ErrorCode}); keeping the old map view.", "warn");
        }

        /// <summary>The account's own city and current construction queue.</summary>
        private void HandleCityInfoReply(byte[] body)
        {
            CityInfoSnapshot snapshot;
            try
            {
                snapshot = Protocol.ParseCityInfoSnapshot(body);
            }
            catch (ProtocolError exception)
            {
                Log($"Could not decode the city of this account: {exception.Message}", "warn");
                lock (_cityGrowthLock)
                    _cityGrowthProbePending = false;
                return;
            }

            var level = snapshot.Buildings
                .Where(building => building.Type == Protocol.TradingPostBuildingType)
                .Select(building => (uint?)building.Level)
                .Max();
            uint newLevel;
            bool changed;
            lock (_transportLock)
            {
                var before = _tradingPostKnown ? _tradingPostLevel : uint.MaxValue;
                _tradingPostLevel = level ?? 0;
                _tradingPostKnown = true;
                newLevel = _tradingPostLevel;
                changed = before != newLevel;
            }

            EmitTransportInfo();
            if (changed)
            {
                if (newLevel == 0)
                    Log("This account has no Trading Post yet, so it cannot send resources.", "warn");
                else
                    Log($"Trading Post level {newLevel} " +
                        $"({TradingPostLevels.Find(newLevel)?.TradingLoad ?? 0:N0} per transport).");
            }

            // The same city reply settles whether the Refinery building stands
            // in this account: the card button turns red (and locks) without it.
            if (snapshot.CityKnown && snapshot.ErrorCode == 0)
            {
                var refineryPresent = snapshot.Buildings
                    .Any(building => building.Type == RefineryBuilding.TypeId);
                SetRefineryBuildingKnown(refineryPresent);
            }

            var shouldPlan = false;
            lock (_cityGrowthLock)
            {
                var previous = _citySnapshot;
                if (!snapshot.QueueKnown && previous?.QueueKnown == true)
                {
                    snapshot = new CityInfoSnapshot
                    {
                        Buildings = snapshot.Buildings,
                        Works = previous.Works,
                        QueueSlots = previous.QueueSlots,
                        CityKnown = snapshot.CityKnown,
                        QueueKnown = true,
                        SecondQueueOpen = previous.SecondQueueOpen,
                        ErrorCode = snapshot.ErrorCode
                    };
                }

                _citySnapshot = snapshot;
                _growUpSnapshotVersion++;
                if (_cityGrowthProbePending)
                {
                    _cityGrowthProbePending = false;
                    shouldPlan = _cityGrowthEnabled;
                }
            }

            lock (_growUpLock)
                _growUpProbePending = false;

            EmitCityQueueState();
            if (shouldPlan)
                RecommendCityUpgrade(snapshot);
        }

        private void HandleCityBuildQueueNotice(byte[] body)
        {
            CityBuildQueueSnapshot queue;
            try
            {
                queue = Protocol.ParseCityBuildQueueNotice(body);
            }
            catch (ProtocolError exception)
            {
                Log($"Could not decode the city construction queue update: {exception.Message}", "warn");
                return;
            }

            lock (_cityGrowthLock)
            {
                var previous = _citySnapshot;
                _citySnapshot = new CityInfoSnapshot
                {
                    Buildings = previous?.Buildings ?? Array.Empty<CityBuildingInfo>(),
                    Works = queue.Works,
                    QueueSlots = queue.QueueSlots,
                    CityKnown = previous?.CityKnown ?? false,
                    QueueKnown = queue.Known,
                    SecondQueueOpen = queue.SecondQueueOpen,
                    ErrorCode = previous?.ErrorCode ?? 0
                };
                _growUpSnapshotVersion++;
            }

            RecordPendingGrowUpServerCost(queue);
            EmitCityQueueState();
        }

        private void RecordPendingGrowUpServerCost(CityBuildQueueSnapshot queue)
        {
            PendingCityUpgrade? pending;
            lock (_growUpLock)
                pending = _growUpSent;
            if (pending is not { } upgrade)
                return;

            var work = queue.Works.FirstOrDefault(item =>
                item.BuildingId == upgrade.BuildingInstanceId &&
                item.Resources is { Count: > 0 });
            if (work is null)
                return;

            var atUtc = work.StartTime > 0 && work.StartTime <= long.MaxValue
                ? DateTimeOffset.FromUnixTimeSeconds((long)work.StartTime).UtcDateTime
                : DateTime.UtcNow;
            RecordCityUpgradeHistory(
                upgrade.BuildingInstanceId,
                upgrade.Type,
                upgrade.FromLevel,
                upgrade.Level,
                GrowUpBuildingName(upgrade.Type),
                upgrade.Rule,
                atUtc,
                work.Resources);
        }

        private void EmitCityQueueState()
        {
            CityInfoSnapshot? snapshot;
            lock (_cityGrowthLock)
                snapshot = _citySnapshot;

            var connected = _game is not null;
            var known = connected && snapshot is { QueueKnown: true, ErrorCode: 0 };
            var now = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var queueWorks = known ? snapshot!.Works.ToArray() : Array.Empty<CityBuildWorkInfo>();
            var activeCount = queueWorks.Count(work => work.EndTime == 0 || work.EndTime > now);
            var queueSlots = known ? snapshot!.QueueSlots : Array.Empty<CityBuildWorkInfo>();
            var workerCountKnown = known && snapshot!.WorkerCountKnown(now);
            var workerCount = workerCountKnown ? snapshot!.WorkerCount(now) : 0;
            var idleCount = workerCountKnown ? snapshot!.IdleWorkerCount(now) : 0;
            var works = new JsonArray();
            for (var index = 0; index < queueWorks.Length; index++)
            {
                var work = queueWorks[index];
                var building = snapshot!.Buildings.FirstOrDefault(item => item.Id == work.BuildingId);
                var name = building is null
                    ? $"Building #{work.BuildingId}"
                    : GrowUpBuildingName(building.Type);
                var active = work.EndTime == 0 || work.EndTime > now;
                var remaining = work.EndTime == 0
                    ? (ulong?)null
                    : active ? work.EndTime - now : 0;
                works.Add(new JsonObject
                {
                    ["worker"] = work.QueueIndex + 1,
                    ["queue_index"] = work.QueueIndex,
                    ["work_id"] = JsonValue.Create(work.Id),
                    ["building_id"] = JsonValue.Create(work.BuildingId),
                    ["building_type"] = building?.Type ?? 0,
                    ["building_name"] = name,
                    ["building_level"] = building?.Level ?? 0,
                    ["end_time"] = work.EndTime,
                    ["active"] = active,
                    ["remaining_seconds"] = remaining is { } seconds
                        ? JsonValue.Create(seconds)
                        : null,
                    ["resources"] = CreateCityBuildResourceArray(work.Resources)
                });
            }

            var workerSlots = new JsonArray();
            foreach (var slot in queueSlots)
            {
                var building = slot.BuildingId == 0
                    ? null
                    : snapshot!.Buildings.FirstOrDefault(item => item.Id == slot.BuildingId);
                var active = slot.BuildingId != 0 && (slot.EndTime == 0 || slot.EndTime > now);
                var state = active
                    ? "working"
                    : slot.BuildingId != 0
                        ? "awaiting_update"
                        : !snapshot!.IsQueueSlotUnlockKnown(slot, now)
                            ? "vip_unknown"
                            : snapshot.IsQueueSlotUnlocked(slot, now)
                                ? slot.ExpiredTime > now && !(slot.Id == 2 && snapshot.SecondQueueOpen)
                                    ? "temporary"
                                    : "idle"
                                : "locked";
                var remaining = slot.EndTime == 0 || slot.EndTime <= now
                    ? (ulong?)null
                    : slot.EndTime - now;
                var unlockRemaining = slot.ExpiredTime > now ? slot.ExpiredTime - now : (ulong?)null;
                workerSlots.Add(new JsonObject
                {
                    ["worker"] = slot.QueueIndex + 1,
                    ["queue_index"] = slot.QueueIndex,
                    ["slot_id"] = slot.Id,
                    ["state"] = state,
                    ["building_id"] = slot.BuildingId,
                    ["building_type"] = building?.Type ?? 0,
                    ["building_name"] = building is null
                        ? null
                        : GrowUpBuildingName(building.Type),
                    ["building_level"] = building?.Level ?? 0,
                    ["end_time"] = slot.EndTime,
                    ["remaining_seconds"] = remaining is { } seconds
                        ? JsonValue.Create(seconds)
                        : null,
                    ["unlock_time"] = slot.ExpiredTime,
                    ["unlock_remaining_seconds"] = unlockRemaining is { } unlockSeconds
                        ? JsonValue.Create(unlockSeconds)
                        : null,
                    ["resources"] = CreateCityBuildResourceArray(slot.Resources)
                });
            }

            _emit("city_queue_state", Id, new JsonObject
            {
                ["connected"] = connected,
                ["city_known"] = snapshot?.CityKnown ?? false,
                ["known"] = known,
                ["worker_count_known"] = workerCountKnown,
                ["worker_count"] = workerCountKnown ? JsonValue.Create(workerCount) : null,
                ["active_count"] = known ? JsonValue.Create(activeCount) : null,
                ["idle_count"] = workerCountKnown ? JsonValue.Create(idleCount) : null,
                ["works"] = works,
                ["worker_slots"] = workerSlots
            });
        }

        private static JsonArray CreateCityBuildResourceArray(
            IReadOnlyList<CityBuildWorkResource>? resources)
        {
            var result = new JsonArray();
            if (resources is null)
                return result;

            foreach (var resource in resources)
            {
                result.Add(new JsonObject
                {
                    ["type"] = resource.Type,
                    ["id"] = resource.Id,
                    ["amount"] = resource.Amount
                });
            }

            return result;
        }

        private void ToggleCityGrowth()
        {
            if (_game is null)
            {
                EmitCityGrowthState(false, "disconnected",
                    "Connect this account before starting city growth.");
                return;
            }

            bool enabled;
            lock (_cityGrowthLock)
            {
                enabled = !_cityGrowthEnabled;
                _cityGrowthEnabled = enabled;
                _cityGrowthProbePending = enabled;
            }

            if (!enabled)
            {
                EmitCityGrowthState(false, "stopped", "City-growth recommendations stopped.");
                return;
            }

            EmitCityGrowthState(true, "started",
                "Checking the local building rules against the current read-only city and resource state.");
            if (!RequestCityInfo(force: true))
            {
                StopCityGrowth("Could not request the current city state.", report: true, status: "error");
                return;
            }

            Log("City growth started; refreshing building and queue state.");
        }

        private void PollCityGrowth()
        {
            lock (_cityGrowthLock)
            {
                if (_cityGrowthProbePending)
                    return;
                _cityGrowthEnabled = true;
                _cityGrowthProbePending = true;
            }

            if (!RequestCityInfo(force: true))
            {
                lock (_cityGrowthLock)
                    _cityGrowthProbePending = false;
                EmitCityGrowthState(true, "waiting",
                    "Waiting for a connection before refreshing the city.");
            }
        }

        private void RecommendCityUpgrade(CityInfoSnapshot snapshot)
        {
            if (snapshot.ErrorCode != 0)
            {
                StopCityGrowth(
                    $"The game rejected the city-state request (error {snapshot.ErrorCode}).",
                    report: true,
                    status: "error");
                return;
            }
            if (!snapshot.CityKnown)
            {
                StopCityGrowth("The current city could not be decoded; no recommendation was made.",
                    report: true, status: "unknown");
                return;
            }

            PlayerBaseInfo? player;
            lock (_playerLock)
                player = _playerBase;
            if (player is null)
            {
                StopCityGrowth("Current resource balances are unavailable; no recommendation was made.",
                    report: true, status: "unknown");
                return;
            }

            CityGrowthCatalog catalog;
            try
            {
                catalog = CityGrowthCatalog.LoadDefault();
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException)
            {
                StopCityGrowth($"Could not load local building rules: {exception.Message}",
                    report: true, status: "error");
                return;
            }

            var balances = new CityResourceBalances(player.Food, player.Wood, player.Steel, player.Oil);
            var recommendation = CityGrowthPlanner.RecommendNext(snapshot, balances, catalog);
            if (recommendation is null)
            {
                StopCityGrowth("No matching next-level rule was found for this city.",
                    report: true, status: "unknown");
                return;
            }

            var message = DescribeRecommendation(recommendation, catalog, balances);
            StopCityGrowth(message, report: true, status: "recommendation");
        }

        private static string DescribeRecommendation(
            CityGrowthRecommendation recommendation,
            CityGrowthCatalog catalog,
            CityResourceBalances balances)
        {
            var action = recommendation.BuildingId == recommendation.TargetBuildingId
                ? $"building {recommendation.BuildingId}"
                : $"building {recommendation.BuildingId} as a prerequisite for " +
                  $"building {recommendation.TargetBuildingId} level {recommendation.TargetLevel}";

            var status = recommendation.Status switch
            {
                "ready" => "Recommended next step",
                "resources" => "Waiting for resources",
                "missing_building" => "A required building is not present in the city",
                "in_progress" => "A required building is already under construction",
                "dependency_cycle" => "The local building rules contain a dependency cycle",
                "ambiguous_rule" => "The game has multiple AB variants with different requirements; no variant was guessed",
                "missing_rule" => "A required building-level rule is missing",
                _ => "No safe recommendation is available"
            };
            var details = new List<string>();
            if (recommendation.Status == "missing_building")
            {
                details.Add($"{status}: building {recommendation.MissingBuilding?.BuildingId ?? recommendation.BuildingId} " +
                            $"must reach level {recommendation.MissingBuilding?.Level ?? recommendation.NextLevel} " +
                            $"before the target can be planned.");
            }
            else
            {
                details.Add($"{status}: upgrade {action} from level {recommendation.CurrentLevel} " +
                            $"to {recommendation.NextLevel}.");
            }

            if (recommendation.Rule is { } rule)
            {
                foreach (var requirement in rule.Resources)
                {
                    var available = balances.Get(requirement.Type, requirement.Id);
                    details.Add($"{catalog.ResourceName(requirement.Type, requirement.Id)}: " +
                                $"{available:N0}/{requirement.Amount:N0} required");
                }

                if (rule.Buildings.Count > 0)
                    details.Add("Building prerequisites: " +
                                string.Join(", ", rule.Buildings.Select(item =>
                                    $"{item.BuildingId} level {item.Level}")));
                details.Add($"Construction time: {TimeSpan.FromSeconds(rule.TimeSeconds)}.");
            }

            if (recommendation.MissingBuilding is { } missing)
                details.Add($"Missing building {missing.BuildingId} level {missing.Level}.");

            return "Read-only city plan. " + string.Join(" ", details);
        }

        private void StopCityGrowth(string message, bool report, string status = "stopped")
        {
            bool wasEnabled;
            lock (_cityGrowthLock)
            {
                wasEnabled = _cityGrowthEnabled;
                _cityGrowthEnabled = false;
                _cityGrowthProbePending = false;
            }

            if (report || wasEnabled)
                EmitCityGrowthState(false, status, message);
            if (report || wasEnabled)
                Log(message, status == "error" ? "warn" : "info");
        }

        private void EmitCityGrowthState(bool enabled, string status, string message) =>
            _emit("city_growth_state", Id, new JsonObject
            {
                ["enabled"] = enabled,
                ["status"] = status,
                ["message"] = message
            });

        // ---- Refinery (Smelting Vat, TroopEquipFarm) -------------------------
        //
        // The Refinery's own messages carry the whole TroopEquipFarmInfo, so
        // the server stay authoritative: Query refreshes it, Plant starts a
        // timed refine on empty vats, Harvest collects finished alloys (to
        // the pending awards or straight to the bag), GetBagRes moves the
        // pending awards into the bag, and Uplev raises the Refinery level.
        // Exactly one request is in flight at a time.
        private static long RefineryNowUnix() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        /// <summary>TroopEquipFarmNotOpen: the server says this account has no Refinery.</summary>
        private const int RefineryNotOpenError = 24107;

        /// <summary>
        /// Record whether the Refinery building stands in this account's city
        /// (from the city reply, a building update, or the farm Open flag) and
        /// tell the window, whose button turns red and disables itself when
        /// the building is known to be missing. Logs only on transitions.
        /// </summary>
        private void SetRefineryBuildingKnown(bool present)
        {
            bool changed;
            lock (_refineryLock)
            {
                changed = !_refineryBuildingKnown || _refineryBuildingPresent != present;
                _refineryBuildingKnown = true;
                _refineryBuildingPresent = present;
            }

            if (!changed)
                return;
            EmitRefineryBuilding();
            Log(present
                ? "Refinery building detected in this account's city."
                : "This account has no Refinery building yet, so the Refinery automation cannot run.",
                present ? "info" : "warn");
        }

        private void EmitRefineryBuilding()
        {
            bool known;
            bool present;
            lock (_refineryLock)
            {
                known = _refineryBuildingKnown;
                present = _refineryBuildingPresent;
            }

            _emit("refinery_building", Id, new JsonObject
            {
                ["known"] = known,
                ["present"] = present
            });
        }

        private void HandleRefineryNotOpen()
        {
            SetRefineryBuildingKnown(false);
            StopRefinery("This account has no Refinery building yet.", report: true, status: "no_refinery");
        }

        private void StartRefinery(string? mode)
        {
            if (_game is null)
            {
                EmitRefineryState(false, "disconnected",
                    "Connect this account before starting the Refinery automation.");
                return;
            }

            lock (_refineryLock)
            {
                if (_refineryBuildingKnown && !_refineryBuildingPresent)
                {
                    EmitRefineryState(false, "no_refinery",
                        "This account has no Refinery building yet.");
                    Log("Cannot start the Refinery automation: this account has no Refinery building yet.", "warn");
                    return;
                }
            }

            lock (_refineryLock)
            {
                _refineryEnabled = true;
                _refineryPendingAction = null;
                _refineryFailures = 0;
                _refineryNextActionAt = 0;
                _refineryLastStatusKey = string.Empty;
                _refineryUplevAttempted = null;
                ParseRefineryMode(mode);
            }

            EnsureRefineryWorker();
            EmitRefineryState(true, "started", "Refinery automation started.");
            Log("Refinery automation started.");
            QueryRefinery(null);
        }

        private void StopRefinery(string message, bool report, string status = "stopped")
        {
            bool wasEnabled;
            lock (_refineryLock)
            {
                wasEnabled = _refineryEnabled;
                _refineryEnabled = false;
                _refineryPendingAction = null;
            }

            if (report || wasEnabled)
            {
                EmitRefineryState(false, status, message);
                Log(message, status == "error" ? "warn" : "info");
            }
        }

        /// <summary>Mode flags from the window: plant=0/1, harvest=0/1, levelup=0/1 (all default on).</summary>
        private void ParseRefineryMode(string? mode)
        {
            _refineryAutoPlant = true;
            _refineryAutoHarvest = true;
            _refineryAutoLevel = true;
            if (string.IsNullOrWhiteSpace(mode))
                return;
            foreach (var part in mode.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var pair = part.Split('=', 2);
                if (pair.Length != 2)
                    continue;
                var on = pair[1] is "1" or "true" or "True";
                switch (pair[0].Trim().ToLowerInvariant())
                {
                    case "plant": _refineryAutoPlant = on; break;
                    case "harvest": _refineryAutoHarvest = on; break;
                    case "levelup": _refineryAutoLevel = on; break;
                }
            }
        }

        private void QueryRefinery(string? mode)
        {
            var game = _game;
            if (game is null)
            {
                EmitRefineryInfo(null, 0);
                EmitRefineryState(false, "disconnected",
                    "Connect this account before querying the Refinery.");
                return;
            }

            ulong playerId = 0;
            uint kingdomId = 0;
            if (string.Equals(mode, "self", StringComparison.OrdinalIgnoreCase))
            {
                lock (_farmLock)
                {
                    playerId = _farmPlayerId;
                    kingdomId = _farmKingdomId;
                }
            }

            _ = TrySendRefinery(
                Protocol.BuildRefineryQueryRequest(playerId, kingdomId),
                "query",
                "Could not query the Refinery.");
        }

        private bool TrySendRefinery(byte[] frame, string action, string failureMessage)
        {
            var game = _game;
            if (game is null)
                return false;
            lock (_refineryLock)
            {
                _refineryPendingAction = action;
                _refineryPendingSince = Monotonic.Now;
            }

            try
            {
                game.Send(frame);
                return true;
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or SocketException)
            {
                lock (_refineryLock)
                    _refineryPendingAction = null;
                Log($"{failureMessage} {exception.Message}", "warn");
                return false;
            }
        }

        private void ClearRefineryPending(string action)
        {
            lock (_refineryLock)
            {
                if (string.Equals(_refineryPendingAction, action, StringComparison.Ordinal))
                    _refineryPendingAction = null;
            }
        }

        private void StoreRefineryInfo(RefineryInfo? info)
        {
            if (info is null)
                return;
            lock (_refineryLock)
            {
                _refineryInfo = info;
                _refineryVersion++;
            }

            if (info.Open is { } open)
                SetRefineryBuildingKnown(open);
        }

        private void HandleRefineryQueryReply(byte[] body)
        {
            RefineryQueryReply reply;
            try
            {
                reply = Protocol.ParseRefineryQueryReply(body);
            }
            catch (ProtocolError exception)
            {
                ClearRefineryPending("query");
                Log($"Could not decode the Refinery query reply: {exception.Message}", "warn");
                return;
            }

            ClearRefineryPending("query");
            if (reply.ErrorCode != 0)
            {
                Log($"The server refused the Refinery query (error {reply.ErrorCode}).", "warn");
                EmitRefineryInfo(null, reply.ErrorCode);
                if (reply.ErrorCode == RefineryNotOpenError)
                {
                    HandleRefineryNotOpen();
                    return;
                }

                NoteRefineryFailure("query", reply.ErrorCode);
                return;
            }

            NoteRefinerySuccess();
            StoreRefineryInfo(reply.Info);
            EmitRefineryInfo(reply.Info, 0);
            if (reply.Info is not null)
                Log($"Refinery: {DescribeRefinery(reply.Info)}");
        }

        private void HandleRefineryPlantReply(byte[] body)
        {
            RefineryPlantReply reply;
            try
            {
                reply = Protocol.ParseRefineryPlantReply(body);
            }
            catch (ProtocolError exception)
            {
                ClearRefineryPending("plant");
                Log($"Could not decode the Refinery plant reply: {exception.Message}", "warn");
                return;
            }

            ClearRefineryPending("plant");
            StoreRefineryInfo(reply.Info);
            if (reply.ErrorCode != 0)
            {
                Log($"The server refused to start refining (error {reply.ErrorCode}).", "warn");
                if (reply.ErrorCode == RefineryNotOpenError)
                {
                    HandleRefineryNotOpen();
                    return;
                }

                NoteRefineryFailure("plant", reply.ErrorCode);
                return;
            }

            NoteRefinerySuccess();
            Log($"Refining started on {reply.Lands.Count} vat(s).");
        }

        private void HandleRefineryHarvestReply(byte[] body)
        {
            RefineryHarvestReply reply;
            try
            {
                reply = Protocol.ParseRefineryHarvestReply(body);
            }
            catch (ProtocolError exception)
            {
                ClearRefineryPending("harvest");
                Log($"Could not decode the Refinery harvest reply: {exception.Message}", "warn");
                return;
            }

            ClearRefineryPending("harvest");
            StoreRefineryInfo(reply.Info);
            if (reply.ErrorCode != 0)
            {
                Log($"The server refused the Refinery harvest (error {reply.ErrorCode}).", "warn");
                if (reply.ErrorCode == RefineryNotOpenError)
                {
                    HandleRefineryNotOpen();
                    return;
                }

                NoteRefineryFailure("harvest", reply.ErrorCode);
                return;
            }

            NoteRefinerySuccess();
            Log($"Refinery harvest: {DescribeAwards(reply.Awards)}.");
            EmitRefineryInfo(reply.Info, 0);
        }

        private void HandleRefineryGetBagResReply(byte[] body)
        {
            HandleRefineryActionReply(body, "getbagres", "collect the pending Refinery awards");
        }

        private void HandleRefineryUplevReply(byte[] body)
        {
            HandleRefineryActionReply(body, "uplev", "raise the Refinery level");
        }

        private void HandleRefineryActionReply(byte[] body, string action, string verb)
        {
            RefineryActionReply reply;
            try
            {
                reply = Protocol.ParseRefineryActionReply(body);
            }
            catch (ProtocolError exception)
            {
                ClearRefineryPending(action);
                Log($"Could not decode the Refinery reply: {exception.Message}", "warn");
                return;
            }

            ClearRefineryPending(action);
            StoreRefineryInfo(reply.Info);
            if (reply.ErrorCode != 0)
            {
                Log($"The server refused to {verb} (error {reply.ErrorCode}).", "warn");
                if (reply.ErrorCode == RefineryNotOpenError)
                {
                    HandleRefineryNotOpen();
                    return;
                }

                NoteRefineryFailure(action, reply.ErrorCode);
                return;
            }

            NoteRefinerySuccess();

            if (reply.Awards.Count > 0)
                Log($"Refinery awards received: {DescribeAwards(reply.Awards)}.");
            EmitRefineryInfo(reply.Info, 0);
        }

        private void HandleRefineryNotice(byte[] body)
        {
            RefineryInfo? info;
            try
            {
                info = Protocol.ParseRefineryNotice(body);
            }
            catch (ProtocolError)
            {
                return;
            }

            if (info is null)
                return;
            StoreRefineryInfo(info);
            Log($"Refinery: {DescribeRefinery(info)}", "debug");
            if (_refineryEnabled)
                ScheduleRefinery(1);
        }

        private string DescribeRefinery(RefineryInfo info)
        {
            var now = RefineryNowUnix();
            var empty = info.Lands.Count(land => land.IsEmpty);
            var growing = info.Lands.Where(land => land.IsGrowing(now)).ToList();
            var ready = info.Lands.Count(land => land.IsReady(now));
            var nextReady = growing.Count > 0
                ? growing.Min(land => land.Crop!.HarvestTime)
                : 0;
            var seeds = info.Seeds.Count > 0
                ? string.Join(", ", info.Seeds
                    .GroupBy(seed => seed.SeedId)
                    .OrderBy(group => group.Key)
                    .Select(group => $"seed {group.Key} x{group.Aggregate(0UL, (sum, seed) => sum + seed.SeedNum)}"))
                : "no stored seeds";
            var awards = info.HasPendingAwards ? $", pending awards {DescribeAwards(info.Awards)}" : string.Empty;
            return $"level {info.Level}, exp {info.Exp:N0}, vats {info.Lands.Count} " +
                   $"({empty} empty, {growing.Count} refining, {ready} ready" +
                   (nextReady > 0 ? $", next ready at {nextReady}" : string.Empty) +
                   $"), {seeds}{awards}.";
        }

        private static string DescribeAwards(IReadOnlyList<ResourceGrant> awards)
        {
            if (awards.Count == 0)
                return "(nothing)";
            // Merge identical stacks so the line stays one short sentence.
            var merged = awards
                .GroupBy(award => (award.ResType, award.SubType))
                .Select(group => (ResType: group.Key.ResType, SubType: group.Key.SubType,
                    Value: group.Aggregate(0UL, (sum, award) =>
                        sum > ulong.MaxValue - award.Value ? ulong.MaxValue : sum + award.Value)));
            return string.Join(", ", merged.Select(award =>
                award.ResType == Protocol.BasicResourceType
                    ? $"+{award.Value:N0} {ResourceName(award.SubType)}"
                    : $"+{award.Value:N0} #{award.ResType}:{award.SubType}"));
        }

        private void EmitRefineryInfo(RefineryInfo? info, int errorCode)
        {
            var now = RefineryNowUnix();
            var payload = new JsonObject
            {
                ["known"] = info is not null,
                ["error_code"] = errorCode
            };

            if (info is not null)
            {
                var lands = new JsonArray();
                foreach (var land in info.Lands)
                {
                    lands.Add(new JsonObject
                    {
                        ["land_id"] = land.LandId,
                        ["seed_id"] = land.Crop?.SeedId ?? 0,
                        ["crop_id"] = land.Crop?.CropId ?? 0,
                        ["harvest_time"] = land.Crop?.HarvestTime ?? 0,
                        ["reward_id"] = land.RewardId,
                        ["state"] = land.IsEmpty ? "empty" : land.IsReady(now) ? "ready" : "growing"
                    });
                }

                var seeds = new JsonArray();
                foreach (var seed in info.Seeds)
                {
                    seeds.Add(new JsonObject
                    {
                        ["seed_id"] = seed.SeedId,
                        ["count"] = JsonValue.Create(seed.SeedNum),
                        ["source"] = seed.Source
                    });
                }

                var dailySeeds = new JsonArray();
                foreach (var seed in info.DailySeeds)
                {
                    dailySeeds.Add(new JsonObject
                    {
                        ["seed_id"] = seed.SeedId,
                        ["count"] = JsonValue.Create(seed.SeedNum),
                        ["source"] = seed.Source
                    });
                }

                var awards = new JsonArray();
                foreach (var award in info.Awards)
                {
                    awards.Add(new JsonObject
                    {
                        ["res_type"] = award.ResType,
                        ["sub_type"] = award.SubType,
                        ["value"] = JsonValue.Create(award.Value)
                    });
                }

                var effects = new JsonArray();
                foreach (var effect in info.Effects)
                {
                    effects.Add(new JsonObject
                    {
                        ["type"] = effect.Type,
                        ["num"] = effect.Num
                    });
                }

                payload["open"] = info.Open;
                payload["level"] = info.Level;
                payload["exp"] = JsonValue.Create(info.Exp);
                payload["daily_reset_time"] = info.DailyResetTime;
                payload["lands"] = lands;
                payload["seeds"] = seeds;
                payload["daily_seeds"] = dailySeeds;
                payload["awards"] = awards;
                payload["effects"] = effects;
                payload["settings"] = info.Settings is not { } settings
                    ? null
                    : new JsonObject
                    {
                        ["auto_harvest"] = settings.AutoHarvest,
                        ["auto_seeds"] = new JsonArray(settings.AutoSeeds.Select(seed => (JsonNode)JsonValue.Create(seed)).ToArray()),
                        ["auto_manures"] = new JsonArray(settings.AutoManures.Select(manure => (JsonNode)JsonValue.Create(manure)).ToArray()),
                        ["step"] = settings.Step
                    };
            }

            // The ordinary bag counts of the ore/alloy/oil items, for diagnosis:
            // the Refinery seeds above are the authoritative refine supply,
            // but the comparison shows how the two inventories relate.
            var bag = new JsonObject();
            lock (_itemLock)
            {
                foreach (var itemId in new[]
                         {
                             RefineryBuilding.CommonOreItemId, RefineryBuilding.RareOreItemId,
                             RefineryBuilding.PreciousOreItemId,
                             89010u, 89011u, 89012u, 89013u, 89100u, 89101u, 89102u, 89103u,
                             89200u, 89201u, 89202u
                         })
                {
                    bag[itemId.ToString(CultureInfo.InvariantCulture)] =
                        JsonValue.Create(_bagItems.GetValueOrDefault(itemId));
                }

                bag["known"] = _bagKnown;
            }

            payload["bag"] = bag;
            _emit("refinery_info", Id, payload);
        }

        private void EmitRefineryState(bool enabled, string status, string message)
        {
            RefineryInfo? info;
            lock (_refineryLock)
                info = _refineryInfo;
            var now = RefineryNowUnix();
            var nextReady = info?.Lands
                .Where(land => land.IsGrowing(now))
                .Select(land => land.Crop!.HarvestTime)
                .DefaultIfEmpty(0)
                .Min() ?? 0;
            var key = string.Join("|", enabled, status, message, info?.Level ?? 0, info?.Exp ?? 0,
                info?.Lands.Count(land => land.IsEmpty) ?? 0,
                info?.Lands.Count(land => land.IsReady(now)) ?? 0, nextReady);
            lock (_refineryLock)
            {
                if (string.Equals(_refineryLastStatusKey, key, StringComparison.Ordinal))
                    return;
                _refineryLastStatusKey = key;
            }

            _emit("refinery_state", Id, new JsonObject
            {
                ["enabled"] = enabled,
                ["status"] = status,
                ["message"] = message,
                ["level"] = info?.Level ?? 0,
                ["exp"] = info is null ? null : JsonValue.Create(info.Exp),
                ["lands_total"] = info?.Lands.Count ?? 0,
                ["lands_empty"] = info?.Lands.Count(land => land.IsEmpty) ?? 0,
                ["lands_growing"] = info?.Lands.Count(land => land.IsGrowing(now)) ?? 0,
                ["lands_ready"] = info?.Lands.Count(land => land.IsReady(now)) ?? 0,
                ["next_ready_time"] = nextReady
            });
        }

        /// <summary>Refinement EXP needed to advance from each level
        /// (gameconfig_troopequip_farm_lv Castexp), refreshed by Update Client;
        /// the compiled array is only the no-catalog fallback.</summary>
        private static readonly ulong[] CompiledRefineryLevelExpCosts =
            [5000, 15000, 30000, 50000, 100000, 150000, 200000, 350000, 500000];

        private static IReadOnlyList<ulong> RefineryLevelExpCosts =>
            FarmCatalog.RefineryLevelExpCosts.Count > 0
                ? FarmCatalog.RefineryLevelExpCosts
                : CompiledRefineryLevelExpCosts;

        private void EnsureRefineryWorker()
        {
            if (_shutdown)
            {
                _refineryWorkerStop = true;
                return;
            }

            _refineryWorkerStop = false;
            if (_refineryWorker is { IsAlive: true })
                return;
            _refineryWorker = new Thread(RefineryLoop) { IsBackground = true, Name = $"refinery-{Id}" };
            _refineryWorker.Start();
        }

        private void RefineryLoop()
        {
            while (!_refineryWorkerStop)
            {
                try
                {
                    RefineryTick();
                }
                catch (Exception exception)
                {
                    // A bad tick must never kill the account thread.
                    Log($"Refinery tick failed: {exception.Message}", "warn");
                }

                Thread.Sleep(500);
            }
        }

        private void ScheduleRefinery(double seconds)
        {
            lock (_refineryLock)
                _refineryNextActionAt = Monotonic.Now + Math.Max(0, seconds);
        }

        private void RefineryTick()
        {
            if (!_refineryEnabled || _game is null)
                return;

            bool autoPlant;
            bool autoHarvest;
            bool autoLevel;
            lock (_refineryLock)
            {
                if (_refineryPendingAction is not null)
                {
                    if (Monotonic.Now - _refineryPendingSince <= 25)
                        return;
                    // The reply never arrived: forget the pending request and
                    // refresh the whole state instead of acting on guesses.
                    Log($"Refinery: the {_refineryPendingAction} reply did not arrive; refreshing the state.", "debug");
                    _refineryPendingAction = null;
                    _refineryNextActionAt = Monotonic.Now + 1;
                    return;
                }

                if (Monotonic.Now < _refineryNextActionAt)
                    return;
                autoPlant = _refineryAutoPlant;
                autoHarvest = _refineryAutoHarvest;
                autoLevel = _refineryAutoLevel;
            }

            RefineryInfo? info;
            lock (_refineryLock)
                info = _refineryInfo;

            if (info is null)
            {
                EmitRefineryState(true, "waiting", "Waiting for the Refinery state…");
                if (!TrySendRefinery(Protocol.BuildRefineryQueryRequest(), "query", "Could not query the Refinery."))
                    ScheduleRefinery(10);
                return;
            }

            if (info.Open == false)
            {
                StopRefinery("This account has no Refinery building yet.", report: true, status: "no_refinery");
                return;
            }

            var now = RefineryNowUnix();
            var readyLands = info.Lands.Where(land => land.IsReady(now)).ToList();
            if (autoHarvest && readyLands.Count > 0)
            {
                EmitRefineryState(true, "harvesting",
                    $"Harvesting {readyLands.Count} finished vat(s)…");
                if (!TrySendRefinery(
                        Protocol.BuildRefineryHarvestRequest(autoHarvest: false, toBag: true),
                        "harvest", "Could not harvest the Refinery."))
                    ScheduleRefinery(10);
                return;
            }

            if (autoHarvest && info.HasPendingAwards)
            {
                EmitRefineryState(true, "collecting", "Collecting the pending Refinery awards into the bag…");
                if (!TrySendRefinery(Protocol.BuildRefineryGetBagResRequest(), "getbagres",
                        "Could not collect the pending Refinery awards."))
                    ScheduleRefinery(10);
                return;
            }

            if (autoLevel && CanRefineryLevelUp(info))
            {
                lock (_refineryLock)
                    _refineryUplevAttempted = (info.Level, info.Exp);
                EmitRefineryState(true, "leveling", "Raising the Refinery level…");
                if (!TrySendRefinery(Protocol.BuildRefineryUplevRequest(), "uplev",
                        "Could not raise the Refinery level."))
                    ScheduleRefinery(10);
                return;
            }

            var emptyLands = info.Lands.Where(land => land.IsEmpty).ToList();
            if (autoPlant && emptyLands.Count > 0)
            {
                var plants = PlanRefineryPlant(info, emptyLands);
                if (plants.Count > 0)
                {
                    EmitRefineryState(true, "planting",
                        $"Starting to refine on {plants.Count} empty vat(s)…");
                    if (!TrySendRefinery(Protocol.BuildRefineryPlantRequest(plants), "plant",
                            "Could not start refining."))
                        ScheduleRefinery(10);
                    return;
                }

                EmitRefineryState(true, "waiting_resources",
                    "No ore seeds are available for the empty vats.");
                ScheduleRefinery(NextRefineryWakeDelay(info, now));
                return;
            }

            var growing = info.Lands.Where(land => land.IsGrowing(now)).ToList();
            if (growing.Count > 0)
            {
                var nextReady = growing.Min(land => land.Crop!.HarvestTime);
                EmitRefineryState(true, "waiting",
                    $"Refining in progress; the next vat is ready at {nextReady}.");
                ScheduleRefinery(Math.Max(1, nextReady - now + 1));
                return;
            }

            if (readyLands.Count > 0 && !autoHarvest)
            {
                EmitRefineryState(true, "waiting",
                    $"{readyLands.Count} vat(s) are ready to harvest (auto-harvest is off).");
            }
            else
            {
                EmitRefineryState(true, "waiting", "Waiting for the next Refinery update…");
            }

            ScheduleRefinery(NextRefineryWakeDelay(info, now));
        }

        /// <summary>Seconds until the next meaningful wake: daily seed reset, capped polling.</summary>
        private static double NextRefineryWakeDelay(RefineryInfo info, long now)
        {
            var delay = 60.0;
            if (info.DailyResetTime > now)
                delay = Math.Min(delay, Math.Max(5, info.DailyResetTime - now + 2));
            return delay;
        }

        private bool CanRefineryLevelUp(RefineryInfo info)
        {
            var costs = RefineryLevelExpCosts;
            if (info.Level < 1 || info.Level > costs.Count)
                return false;
            lock (_refineryLock)
            {
                if (_refineryUplevAttempted == (info.Level, info.Exp))
                    return false;
            }

            return info.Exp >= costs[(int)info.Level - 1];
        }

        /// <summary>
        /// Choose a seed for every empty vat. The server's own auto-seed order
        /// wins when configured; otherwise the expiring daily allotment is used
        /// first, then the best stored seed (Precious before Rare before Common).
        /// </summary>
        private static List<RefineryLandPlant> PlanRefineryPlant(
            RefineryInfo info,
            IReadOnlyList<RefineryLandInfo> emptyLands)
        {
            var daily = new Dictionary<uint, ulong>();
            foreach (var seed in info.DailySeeds)
                daily[seed.SeedId] = daily.GetValueOrDefault(seed.SeedId) + seed.SeedNum;
            var stored = new Dictionary<uint, ulong>();
            foreach (var seed in info.Seeds)
                stored[seed.SeedId] = stored.GetValueOrDefault(seed.SeedId) + seed.SeedNum;

            ulong Total(uint seedId) =>
                daily.GetValueOrDefault(seedId) + stored.GetValueOrDefault(seedId);

            var settingsOrder = info.Settings?.AutoSeeds
                .Where(seedId => seedId is RefineryBuilding.CommonSeedId or RefineryBuilding.RareSeedId or RefineryBuilding.PreciousSeedId)
                .Distinct()
                .ToList() ?? [];

            var plants = new List<RefineryLandPlant>();
            foreach (var land in emptyLands)
            {
                uint chosen = 0;
                foreach (var seedId in settingsOrder)
                {
                    if (Total(seedId) > 0)
                    {
                        chosen = seedId;
                        break;
                    }
                }

                if (chosen == 0)
                {
                    chosen = daily.Where(pair => pair.Value > 0)
                        .Select(pair => pair.Key)
                        .DefaultIfEmpty(0u)
                        .Max();
                }

                if (chosen == 0)
                {
                    chosen = stored.Where(pair => pair.Value > 0)
                        .Select(pair => pair.Key)
                        .DefaultIfEmpty(0u)
                        .Max();
                }

                if (chosen == 0)
                    break;

                if (daily.GetValueOrDefault(chosen) > 0)
                    daily[chosen]--;
                else
                    stored[chosen]--;

                plants.Add(new RefineryLandPlant(land.LandId, chosen));
            }

            return plants;
        }

        /// <summary>Book a failed Refinery action: exponential backoff, then a fresh query.</summary>
        private void NoteRefineryFailure(string action, int errorCode)
        {
            double delay;
            lock (_refineryLock)
            {
                _refineryFailures++;
                delay = Math.Min(120, 10 * Math.Pow(2, Math.Min(_refineryFailures - 1, 4)));
                if (_refineryFailures >= 5)
                {
                    _refineryFailures = 0;
                    _refineryPendingAction = null;
                    delay = 1;
                    var job = _game;
                    _ = job;
                    // Refresh the whole state before trying again.
                    ScheduleRefinery(0);
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        if (_refineryEnabled)
                            QueryRefinery(null);
                    });
                    return;
                }
            }

            ScheduleRefinery(delay);
        }

        private void NoteRefinerySuccess()
        {
            lock (_refineryLock)
                _refineryFailures = 0;
            ScheduleRefinery(1);
        }

        // ---- GrowUP (automatic city building upgrades) ---------------------
        //
        // Unlike the one-shot read-only city check above, GrowUP keeps working:
        // it plans with CityGrowthPlanner, sends the real upgrade request
        // (0x2730), then watches the server's construction queue. The queue's
        // EndTime is authoritative — it already includes building-speed buffs
        // and alliance-help reductions — so every queue notice recomputes the
        // wait, and the loop only acts again once the server says the work is
        // done (or the scheduled wake time passes and a fresh city snapshot
        // confirms it).
        private void StartGrowUp(string? mode, bool research, bool heroes, bool useBagResources)
        {
            var city = string.Equals(mode, "city", StringComparison.OrdinalIgnoreCase);
            if (!city && !research && !heroes)
            {
                EmitGrowUpState(false, "no_target",
                    "Select at least one target (city, research lab or heroes) before starting GrowUP.");
                return;
            }

            if (_game is null)
            {
                EmitGrowUpState(false, "disconnected",
                    "Connect this account before starting GrowUP.");
                return;
            }

            (string Status, string Message)? heroStartBlock;
            lock (_growUpLock)
            {
                heroStartBlock = !heroes
                    ? null
                    : _manualHeroExpUsesPending.Count > 0
                        ? ("hero_manual_pending",
                            "A manual hero EXP item use is still awaiting the server reply. " +
                            "Wait for it to finish before starting GrowUP hero upgrades.")
                        : _growUpHeroPending is not null
                            ? ("hero_state_unknown",
                                "A hero EXP request is still unresolved. Wait for fresh hero and bag state before restarting.")
                            : _growUpHeroStateUnknown
                                ? ("hero_state_unknown",
                                    "The result of an earlier hero EXP request is uncertain. " +
                                    "GrowUP can resume after fresh full hero-roster and bag snapshots arrive.")
                                : null;
                if (heroStartBlock is null)
                {
                    _growUpEnabled = true;
                    _growUpCityEnabled = city;
                    _growUpResearchEnabled = research;
                    _growUpHeroesEnabled = heroes;
                    _growUpUseBagResources = useBagResources;
                    _growUpProbePending = true;
                    _growUpNextActionAt = 0;
                    _growUpPlannedVersion = -1;
                    _growUpUpgradeFailures = 0;
                    _growUpSent = null;
                    _growUpSentCreate = null;
                    _growUpCreateFailures = 0;
                    _growUpRejectedCoords.Clear();
                    _growUpResearchNextAt = 0;
                    _growUpResearchFailures = 0;
                    _growUpResearchSentTech = 0;
                    _growUpDealSent = false;
                    _growUpHeroNextAt = 0;
                    _growUpHeroFailures.Clear();
                    _growUpHeroNotOwned.Clear();
                    _growUpHeroPending = null;
                    _growUpResourceOperation = null;
                    _growUpDeniedResourceActionKey = null;
                    _growUpLastStatusKey = string.Empty;
                    _growUpKingdomBuffNextRequestAt = Monotonic.Now + 600;
                }
            }

            if (heroStartBlock is { } blocked)
            {
                EmitGrowUpState(false, blocked.Status, blocked.Message);
                return;
            }

            EnsureGrowUpWorker();
            var targets = string.Join(", ", new[]
            {
                city ? "city buildings" : null,
                research ? "research lab" : null,
                heroes ? "hero EXP" : null
            }.Where(target => target is not null));
            EmitGrowUpState(true, "started", $"GrowUP started ({targets}).");
            Log($"GrowUP started ({targets}).");
            RequestKingdomBuffInfo();
            if (!RequestCityInfo(force: true))
            {
                lock (_growUpLock)
                {
                    _growUpProbePending = false;
                    _growUpNextActionAt = Monotonic.Now + 10;
                }
                EmitGrowUpState(true, "waiting",
                    "Waiting for a connection before refreshing the city.");
            }
        }

        private void StopGrowUp(string message, bool report, string status = "stopped")
        {
            bool wasEnabled;
            lock (_growUpLock)
            {
                wasEnabled = _growUpEnabled;
                _growUpEnabled = false;
                _growUpCityEnabled = false;
                _growUpResearchEnabled = false;
                _growUpHeroesEnabled = false;
                _growUpProbePending = false;
                _growUpSent = null;
                _growUpSentCreate = null;
                if (_growUpHeroPending is not null)
                {
                    _growUpHeroStateUnknown = true;
                    _growUpHeroBagRefreshSeen = false;
                    _growUpHeroRosterRefreshSeen = false;
                }
                _growUpHeroPending = null;
                _growUpResourceOperation = null;
            }

            if (report || wasEnabled)
            {
                EmitGrowUpState(false, status, message);
                Log(message, status == "error" ? "warn" : "info");
            }
        }

        private void ResolveGrowUpResourceDecision(string? requestId, bool approved)
        {
            GrowUpResourceOperation? operation;
            lock (_growUpLock)
            {
                operation = _growUpResourceOperation;
                if (operation is null ||
                    !string.Equals(operation.RequestId, requestId, StringComparison.Ordinal) ||
                    operation.PendingItemId is not null)
                {
                    return;
                }

                if (!approved)
                {
                    _growUpDeniedResourceActionKey = operation.ActionKey;
                    _growUpResourceOperation = null;
                }
                else
                {
                    operation = operation with { ApprovalGranted = true };
                    _growUpResourceOperation = operation;
                }
            }

            if (!approved)
            {
                EmitGrowUpState(true, "waiting_resources",
                    $"Waiting for permission to use bag resources for {operation!.BuildingName}.");
                ScheduleGrowUp(60);
                return;
            }

            UseNextGrowUpResourceItem(operation!);
        }

        private void PauseGrowUpTarget(Action pauseTarget, string message, string status)
        {
            bool anotherTargetEnabled;
            lock (_growUpLock)
            {
                pauseTarget();
                anotherTargetEnabled =
                    _growUpCityEnabled || _growUpResearchEnabled || _growUpHeroesEnabled;
            }

            if (!anotherTargetEnabled)
            {
                StopGrowUp(message, report: true, status);
                return;
            }

            EmitGrowUpState(true, status, message);
            Log(message, status == "error" ? "warn" : "info");
        }

        private void EnsureGrowUpWorker()
        {
            if (_shutdown)
            {
                _growUpWorkerStop = true;
                return;
            }

            _growUpWorkerStop = false;
            if (_growUpWorker is { IsAlive: true })
                return;
            _growUpWorker = new Thread(GrowUpLoop) { IsBackground = true, Name = $"growup-{Id}" };
            _growUpWorker.Start();
        }

        private void GrowUpLoop()
        {
            while (!_growUpWorkerStop)
            {
                try
                {
                    GrowUpTick();
                }
                catch (Exception exception)
                {
                    // A bad tick must never kill the account thread.
                    Log($"GrowUP tick failed: {exception.Message}", "warn");
                }

                Thread.Sleep(500);
            }
        }

        private void GrowUpTick()
        {
            if (!_growUpEnabled)
                return;
            var game = _game;
            if (game is null)
                return;

            if (Monotonic.Now >= _growUpKingdomBuffNextRequestAt)
            {
                lock (_growUpLock)
                    _growUpKingdomBuffNextRequestAt = Monotonic.Now + 600;
                RequestKingdomBuffInfo();
            }

            GrowUpResourceOperation? resourceOperation;
            lock (_growUpLock)
                resourceOperation = _growUpResourceOperation;
            if (resourceOperation is not null)
            {
                if (resourceOperation.PendingItemId is not null &&
                    Monotonic.Now - resourceOperation.PendingSentAt >= 15)
                {
                    var timedOut = false;
                    lock (_growUpLock)
                    {
                        if (_growUpResourceOperation is { } current &&
                            current.RequestId == resourceOperation.RequestId &&
                            current.PendingItemId == resourceOperation.PendingItemId)
                        {
                            _growUpResourceOperation = null;
                            timedOut = true;
                        }
                    }

                    if (timedOut)
                    {
                        PauseGrowUpTarget(
                            () => _growUpCityEnabled = false,
                            "No reply arrived after using an approved resource pack; city upgrades paused to avoid retrying an ambiguous request.",
                            "error");
                    }
                }
                else
                {
                    UseNextGrowUpResourceItem(resourceOperation);
                }
            }

            // The research and hero sub-loops run on their own schedules and
            // are never blocked by the city probe below.
            bool researchEnabled;
            bool heroesEnabled;
            lock (_growUpLock)
            {
                researchEnabled = _growUpResearchEnabled;
                heroesEnabled = _growUpHeroesEnabled;
            }

            if (researchEnabled)
                GrowUpResearchTick(game);
            if (heroesEnabled)
                GrowUpHeroTick(game);

            bool cityEnabled;
            lock (_growUpLock)
                cityEnabled = _growUpCityEnabled;
            if (!cityEnabled)
                return;

            CityInfoSnapshot? snapshot;
            int version;
            lock (_cityGrowthLock)
            {
                snapshot = _citySnapshot;
                version = _growUpSnapshotVersion;
            }

            bool probePending;
            double nextActionAt;
            bool versionChanged;
            lock (_growUpLock)
            {
                probePending = _growUpProbePending;
                nextActionAt = _growUpNextActionAt;
                versionChanged = version != _growUpPlannedVersion;
            }

            if (probePending)
                return;

            if (!versionChanged)
            {
                if (Monotonic.Now < nextActionAt)
                    return;
                // The scheduled wake time passed without any server push:
                // refresh the city from the server before planning again, so
                // we never act on a stale snapshot.
                lock (_growUpLock)
                    _growUpProbePending = true;
                if (!RequestCityInfo(force: true))
                {
                    lock (_growUpLock)
                    {
                        _growUpProbePending = false;
                        _growUpNextActionAt = Monotonic.Now + 10;
                    }
                    EmitGrowUpState(true, "waiting",
                        "Waiting for a connection before refreshing the city.");
                }
                return;
            }

            GrowUpPlanStep(game, snapshot, version);
        }

        private void GrowUpPlanStep(GameClient game, CityInfoSnapshot? snapshot, int version)
        {
            lock (_growUpLock)
                _growUpPlannedVersion = version;

            try
            {
                if (snapshot is null)
                {
                    ScheduleGrowUp(15);
                    EmitGrowUpState(true, "waiting", "Waiting for the city state…");
                    return;
                }
                if (snapshot.ErrorCode != 0)
                {
                    PauseGrowUpTarget(
                        () => _growUpCityEnabled = false,
                        $"The game rejected the city-state request (error {snapshot.ErrorCode}).",
                        "error");
                    return;
                }
                if (!snapshot.CityKnown || snapshot.Buildings.Count == 0)
                {
                    ScheduleGrowUp(15);
                    EmitGrowUpState(true, "unknown", "City data is unavailable yet; retrying.");
                    return;
                }

                PlayerBaseInfo? player;
                lock (_playerLock)
                    player = _playerBase;
                if (player is null)
                {
                    ScheduleGrowUp(15);
                    EmitGrowUpState(true, "waiting", "Waiting for resource balances…");
                    return;
                }

                CityGrowthCatalog catalog;
                try
                {
                    lock (_growUpLock)
                        _growUpCityCatalog ??= CityGrowthCatalog.LoadDefault();
                    catalog = _growUpCityCatalog;
                }
                catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException)
                {
                    PauseGrowUpTarget(
                        () => _growUpCityEnabled = false,
                        $"Could not load local building rules: {exception.Message}",
                        "error");
                    return;
                }

                var nowUnix = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                // Works whose EndTime has passed are finished even if the
                // completion notice has not been processed yet.
                var works = snapshot.Works
                    .Where(work => work.EndTime == 0 || work.EndTime > nowUnix)
                    .ToArray();
                var planningSnapshot = new CityInfoSnapshot
                {
                    Buildings = snapshot.Buildings,
                    Works = works,
                    QueueSlots = snapshot.QueueSlots,
                    CityKnown = true,
                    QueueKnown = snapshot.QueueKnown,
                    SecondQueueOpen = snapshot.SecondQueueOpen,
                    ErrorCode = 0
                };

                PendingCityUpgrade? pendingUpgrade;
                lock (_growUpLock)
                    pendingUpgrade = _growUpSent;
                if (pendingUpgrade is { } pending)
                {
                    var queuedWork = works.FirstOrDefault(
                        work => work.BuildingId == pending.BuildingInstanceId);
                    if (queuedWork is not null)
                    {
                        var remaining = queuedWork.EndTime > nowUnix
                            ? queuedWork.EndTime - nowUnix
                            : 0UL;
                        EmitGrowUpState(true, "upgrading",
                            $"The server confirmed {GrowUpBuildingName(pending.Type)} level {pending.Level} " +
                            $"on worker {queuedWork.QueueIndex + 1}; waiting for completion.",
                            pending.Type, pending.Level, remaining,
                            fromLevel: pending.FromLevel,
                            buildingName: GrowUpBuildingName(pending.Type));
                        ScheduleGrowUp(remaining == 0 ? 30 : remaining + 3);
                        return;
                    }

                    var noConfirmationFor = Monotonic.Now -
                        (pending.AcceptedAt ?? pending.SentAt);
                    if (noConfirmationFor >= 30)
                    {
                        var reason = pending.AcceptedAt is null
                            ? "no server reply or matching construction appeared"
                            : "the server acknowledged the request but no matching construction appeared";
                        PauseGrowUpTarget(
                            () => _growUpCityEnabled = false,
                            $"For {GrowUpBuildingName(pending.Type)} level {pending.Level}, {reason} " +
                            "after refreshing the city. City upgrades paused without retrying an unconfirmed request.",
                            "unconfirmed");
                        return;
                    }

                    var confirmationStatus = pending.AcceptedAt is null
                        ? "awaiting_confirmation"
                        : "verifying_queue";
                    var confirmationMessage = pending.AcceptedAt is null
                        ? $"Waiting for the server reply or queue entry for {GrowUpBuildingName(pending.Type)} " +
                          $"level {pending.Level}."
                        : $"The server acknowledged {GrowUpBuildingName(pending.Type)} level {pending.Level}; " +
                          "checking the construction queue before continuing.";
                    EmitGrowUpState(true, confirmationStatus, confirmationMessage,
                        pending.Type, pending.Level,
                        fromLevel: pending.FromLevel,
                        buildingName: GrowUpBuildingName(pending.Type));
                    ScheduleGrowUp(5);
                    return;
                }

                var balances = new CityResourceBalances(player.Food, player.Wood, player.Steel, player.Oil);
                var recommendation = CityGrowthPlanner.RecommendNext(planningSnapshot, balances, catalog);
                if (recommendation is null)
                {
                    if (works.Length > 0)
                    {
                        var nextEnd = works
                            .Where(work => work.EndTime > 0)
                            .Select(work => work.EndTime)
                            .DefaultIfEmpty(nowUnix)
                            .Min();
                        var remaining = nextEnd > nowUnix ? nextEnd - nowUnix : 0;
                        EmitGrowUpState(true, "waiting_build",
                            $"Waiting for the current construction to finish ({FormatGrowDuration(remaining)}).",
                            etaSeconds: remaining);
                        ScheduleGrowUp(remaining + 3);
                    }
                    else if (CityGrowthPlanner.IsComplete(planningSnapshot, catalog))
                    {
                        PauseGrowUpTarget(
                            () => _growUpCityEnabled = false,
                            "All available city building upgrades are complete.",
                            "done");
                    }
                    else
                    {
                        PauseGrowUpTarget(
                            () => _growUpCityEnabled = false,
                            "No applicable city upgrade rules were found; re-extract the city catalog from the current game client.",
                            "blocked");
                    }
                    return;
                }

                // The Research Lab is a research prerequisite, not a city
                // planner target: when research is on and the lab is not
                // placed yet, place it before any building upgrade.
                bool researchEnabled;
                lock (_growUpLock)
                    researchEnabled = _growUpResearchEnabled;
                if (researchEnabled && recommendation.Status is not "in_progress")
                {
                    ScienceCatalog? science = null;
                    try
                    {
                        science = GrowUpScienceCatalog();
                    }
                    catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException)
                    {
                        Log($"Could not load the science catalog: {exception.Message}", "warn");
                    }

                    if (science is not null &&
                        !planningSnapshot.Buildings.Any(building => building.Type == science.LabBuildingId))
                    {
                        TrySendGrowCreate(game,
                            new CityBuildingRequirement(science.LabBuildingId, 1),
                            planningSnapshot, catalog, balances);
                        return;
                    }
                }

                switch (recommendation.Status)
                {
                    case "ready":
                        TrySendGrowUpgrade(game, recommendation, planningSnapshot, catalog);
                        break;
                    case "in_progress":
                    {
                        var nextEnd = works
                            .Where(work => work.EndTime > 0)
                            .Select(work => work.EndTime)
                            .DefaultIfEmpty(nowUnix)
                            .Min();
                        var remaining = nextEnd > nowUnix ? nextEnd - nowUnix : 0;
                        EmitGrowUpState(true, "waiting_build",
                            $"{GrowUpBuildingName(recommendation.BuildingId)} to level {recommendation.NextLevel} is under construction; " +
                            $"finishes in {FormatGrowDuration(remaining)} (alliance help can shorten it).",
                            recommendation.BuildingId, recommendation.NextLevel, remaining,
                            fromLevel: recommendation.CurrentLevel,
                            buildingName: GrowUpBuildingName(recommendation.BuildingId));
                        ScheduleGrowUp(remaining + 3);
                        break;
                    }
                    case "resources":
                        HandleGrowUpResourceShortage(
                            recommendation.BuildingId,
                            recommendation.NextLevel,
                            GrowUpBuildingName(recommendation.BuildingId),
                            recommendation.ResourceDeficits,
                            catalog);
                        break;
                    case "missing_building":
                    {
                        // Not placed yet: GrowUP places it itself on a free
                        // tile (level 1), then the normal upgrade path takes
                        // over on the next passes.
                        var missing = recommendation.MissingBuilding
                                      ?? new CityBuildingRequirement(recommendation.BuildingId, recommendation.NextLevel);
                        TrySendGrowCreate(game, missing, planningSnapshot, catalog, balances);
                        break;
                    }
                    case "queue_unknown":
                        ScheduleGrowUp(10);
                        EmitGrowUpState(true, "waiting",
                            "Construction queue state is not known yet; retrying.");
                        break;
                    case "ambiguous_rule":
                        PauseGrowUpTarget(
                            () => _growUpCityEnabled = false,
                            $"{GrowUpBuildingName(recommendation.BuildingId)} (#{recommendation.BuildingId}) level {recommendation.NextLevel} has multiple " +
                            "different rule variants; GrowUP will not guess which one applies.",
                            "blocked");
                        break;
                    case "missing_rule":
                        PauseGrowUpTarget(
                            () => _growUpCityEnabled = false,
                            $"No local rule for {GrowUpBuildingName(recommendation.BuildingId)} (#{recommendation.BuildingId}) level {recommendation.NextLevel}. " +
                            "Re-extract the city catalog from the current game client.",
                            "blocked");
                        break;
                    default:
                        PauseGrowUpTarget(
                            () => _growUpCityEnabled = false,
                            $"GrowUP cannot continue city upgrades ({recommendation.Status}).",
                            "blocked");
                        break;
                }
            }
            catch (Exception exception)
            {
                Log($"GrowUP planning failed: {exception.Message}", "warn");
                ScheduleGrowUp(15);
            }
        }

        private void HandleGrowUpResourceShortage(
            uint buildingType,
            uint level,
            string buildingName,
            IReadOnlyList<CityResourceDeficit> deficits,
            CityGrowthCatalog catalog)
        {
            GrowUpResourceOperation? existingOperation;
            bool useWithoutPrompt;
            string? deniedActionKey;
            lock (_growUpLock)
            {
                existingOperation = _growUpResourceOperation;
                useWithoutPrompt = _growUpUseBagResources;
                deniedActionKey = _growUpDeniedResourceActionKey;
            }

            if (existingOperation is not null)
            {
                EmitGrowUpState(true, "waiting_resources",
                    existingOperation.ApprovalGranted
                        ? $"Using approved bag resources for {existingOperation.BuildingName}."
                        : $"Waiting for your decision about bag resources for {existingOperation.BuildingName}.",
                    buildingType, level, buildingName: buildingName);
                ScheduleGrowUp(10);
                return;
            }

            bool bagKnown;
            Dictionary<uint, ulong> bag;
            lock (_itemLock)
            {
                bagKnown = _bagKnown;
                bag = new Dictionary<uint, ulong>(_bagItems);
            }

            var itemCatalog = ItemCatalog.UsableResourceItems();
            var resourceRows = deficits.Select(deficit =>
            {
                var resourceKey = GrowUpResourcePlanner.ResourceKey(
                    deficit.ResourceType, deficit.ResourceId);
                var bagAmount = bagKnown && resourceKey is not null
                    ? GrowUpResourcePlanner.AvailableAmount(resourceKey, bag, itemCatalog)
                    : 0UL;
                return (Deficit: deficit, Key: resourceKey, BagAmount: bagAmount);
            }).ToArray();

            var details = string.Join("; ", resourceRows.Select(row =>
                $"{catalog.ResourceName(row.Deficit.ResourceType, row.Deficit.ResourceId)}: " +
                $"need {row.Deficit.Required - row.Deficit.Available:N0}, " +
                $"city {row.Deficit.Available:N0}/{row.Deficit.Required:N0}, " +
                (bagKnown ? $"bag {row.BagAmount:N0}" : "bag inventory unknown")));

            if (!bagKnown)
            {
                EmitGrowUpState(true, "waiting_resources",
                    $"Waiting for the bag inventory before deciding whether it can cover {buildingName}: {details}.",
                    buildingType, level, buildingName: buildingName);
                ScheduleGrowUp(15);
                return;
            }

            var plan = GrowUpResourcePlanner.Plan(deficits, bag, itemCatalog);
            if (plan is null || plan.Count == 0)
            {
                EmitGrowUpState(true, "waiting_resources",
                    $"Waiting for resources to upgrade {buildingName} to level {level}; bag stock cannot cover the full shortage. {details}.",
                    buildingType, level, buildingName: buildingName);
                ScheduleGrowUp(60);
                return;
            }

            var actionKey = $"{buildingType}:{level}:" + string.Join("|", deficits
                .OrderBy(deficit => deficit.ResourceType)
                .ThenBy(deficit => deficit.ResourceId)
                .Select(deficit =>
                    $"{deficit.ResourceType}/{deficit.ResourceId}/{deficit.Required}/{deficit.Available}"));

            if (string.Equals(deniedActionKey, actionKey, StringComparison.Ordinal))
            {
                EmitGrowUpState(true, "waiting_resources",
                    $"Waiting for resources to upgrade {buildingName}; permission to use bag items was declined. {details}.",
                    buildingType, level, buildingName: buildingName);
                ScheduleGrowUp(60);
                return;
            }

            var operation = new GrowUpResourceOperation(
                Guid.NewGuid().ToString("N"),
                actionKey,
                buildingType,
                level,
                buildingName,
                plan,
                ApprovalGranted: useWithoutPrompt);
            lock (_growUpLock)
            {
                if (_growUpResourceOperation is not null)
                {
                    ScheduleGrowUp(10);
                    return;
                }

                _growUpResourceOperation = operation;
            }

            if (useWithoutPrompt)
            {
                UseNextGrowUpResourceItem(operation);
                return;
            }

            var resources = new JsonArray();
            foreach (var row in resourceRows)
            {
                resources.Add(new JsonObject
                {
                    ["name"] = catalog.ResourceName(row.Deficit.ResourceType, row.Deficit.ResourceId),
                    ["required"] = JsonValue.Create(row.Deficit.Required),
                    ["city_amount"] = JsonValue.Create(row.Deficit.Available),
                    ["shortage"] = JsonValue.Create(row.Deficit.Required - row.Deficit.Available),
                    ["bag_amount"] = JsonValue.Create(row.BagAmount)
                });
            }

            _emit("growup_resource_consent", Id, new JsonObject
            {
                ["request_id"] = operation.RequestId,
                ["building_name"] = buildingName,
                ["building_type"] = buildingType,
                ["level"] = level,
                ["resources"] = resources
            });
            EmitGrowUpState(true, "waiting_resources",
                $"Bag resources can cover the shortage for {buildingName} to level {level}; waiting for your approval.",
                buildingType, level, buildingName: buildingName);
            ScheduleGrowUp(10);
        }

        private void UseNextGrowUpResourceItem(GrowUpResourceOperation operation)
        {
            GrowUpResourceItemUse? itemUse = null;
            lock (_growUpLock)
            {
                if (_growUpResourceOperation is not { } current ||
                    current.RequestId != operation.RequestId ||
                    current.PendingItemId is not null)
                {
                    return;
                }

                if (current.NextItemIndex >= current.Items.Count)
                {
                    _growUpResourceOperation = null;
                }
                else
                {
                    itemUse = current.Items[current.NextItemIndex];
                    _growUpResourceOperation = current with
                    {
                        PendingItemId = itemUse.ItemId,
                        PendingItemCount = itemUse.Count,
                        PendingSentAt = Monotonic.Now
                    };
                }
            }

            if (itemUse is null)
            {
                lock (_growUpLock)
                    _growUpProbePending = true;
                if (!RequestCityInfo(force: true))
                {
                    lock (_growUpLock)
                    {
                        _growUpProbePending = false;
                        _growUpNextActionAt = Monotonic.Now + 10;
                    }
                    EmitGrowUpState(true, "waiting_resources",
                        "Resource packs were accepted; waiting to refresh the city before upgrading.");
                    return;
                }

                ScheduleGrowUp(10);
                return;
            }

            var game = _game;
            if (game is null)
            {
                lock (_growUpLock)
                    _growUpResourceOperation = null;
                PauseGrowUpTarget(
                    () => _growUpCityEnabled = false,
                    "The account disconnected before the approved resource packs could be used.",
                    "error");
                return;
            }

            bool bagKnown;
            ulong available;
            lock (_itemLock)
            {
                bagKnown = _bagKnown;
                available = _bagItems.GetValueOrDefault(itemUse.ItemId);
            }

            if (!bagKnown || available < itemUse.Count)
            {
                lock (_growUpLock)
                    _growUpResourceOperation = null;
                EmitGrowUpState(true, "waiting_resources",
                    $"Bag stock changed before {itemUse.Count:N0} × {ItemCatalog.Find(itemUse.ItemId)?.Name ?? $"item {itemUse.ItemId}"} could be used; waiting for updated resources.");
                ScheduleGrowUp(60);
                return;
            }

            lock (_growUpLock)
            {
                if (_growUpResourceOperation is { } current &&
                    current.RequestId == operation.RequestId &&
                    current.PendingItemId == itemUse.ItemId)
                {
                    _growUpResourceOperation = current with
                    {
                        PendingBagCountBefore = available,
                        PendingSentAt = Monotonic.Now
                    };
                }
            }

            try
            {
                game.Send(Protocol.BuildItemUseRequest(itemUse.ItemId, itemUse.Count));
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException
                                               or SocketException or InvalidOperationException)
            {
                lock (_growUpLock)
                    _growUpResourceOperation = null;
                PauseGrowUpTarget(
                    () => _growUpCityEnabled = false,
                    $"Could not confirm sending the approved resource pack: {exception.Message}",
                    "error");
                return;
            }

            EmitGrowUpState(true, "waiting_resources",
                $"Using {itemUse.Count:N0} × {ItemCatalog.Find(itemUse.ItemId)?.Name ?? $"item {itemUse.ItemId}"} for {operation.BuildingName}.");
            ScheduleGrowUp(10);
        }

        private void HandleGrowUpResourceItemUseReply(ItemUseResult result)
        {
            GrowUpResourceOperation? operation;
            GrowUpResourceOperation? pendingOperation;
            bool failed;
            lock (_growUpLock)
            {
                operation = _growUpResourceOperation;
                if (operation?.PendingItemId != result.Id)
                    return;
                pendingOperation = operation;

                failed = !result.Success || result.Count != operation.PendingItemCount;
                if (failed)
                {
                    _growUpResourceOperation = null;
                }
                else
                {
                    operation = operation with
                    {
                        NextItemIndex = operation.NextItemIndex + 1,
                        PendingItemId = null,
                        PendingItemCount = 0,
                        PendingBagCountBefore = 0,
                        PendingSentAt = 0
                    };
                    _growUpResourceOperation = operation;
                }
            }

            var bagCountChanged = false;
            ulong updatedBagCount = 0;
            if (result.Success && pendingOperation is not null)
            {
                lock (_itemLock)
                {
                    var currentCount = _bagItems.GetValueOrDefault(result.Id);
                    var expectedCount = pendingOperation.PendingBagCountBefore > result.Count
                        ? pendingOperation.PendingBagCountBefore - result.Count
                        : 0;
                    if (currentCount == pendingOperation.PendingBagCountBefore)
                    {
                        _bagItems[result.Id] = expectedCount;
                        updatedBagCount = expectedCount;
                        bagCountChanged = true;
                    }
                }
            }
            if (bagCountChanged)
                EmitBagItem(result.Id, updatedBagCount);

            if (failed)
            {
                PauseGrowUpTarget(
                    () => _growUpCityEnabled = false,
                    result.Success
                        ? "The game accepted a different number of resource packs than requested; city upgrades paused to prevent an incorrect spend."
                        : $"The game refused the resource pack (error {result.ErrorCode}); city upgrades paused.",
                    "error");
                return;
            }

            ScheduleGrowUp(0);
        }

        private void TrySendGrowUpgrade(
            GameClient game,
            CityGrowthRecommendation recommendation,
            CityInfoSnapshot snapshot,
            CityGrowthCatalog catalog)
        {
            var nowUnix = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var availableQueueIndex = snapshot.FirstFreeQueueIndex(nowUnix);
            if (availableQueueIndex is null)
            {
                var nextEnd = snapshot.Works
                    .Where(work => work.EndTime > nowUnix)
                    .Select(work => work.EndTime)
                    .DefaultIfEmpty(0UL)
                    .Min();
                var remaining = nextEnd > nowUnix ? nextEnd - nowUnix : 0UL;
                EmitGrowUpState(true, "waiting_build",
                    remaining > 0
                        ? $"No unlocked idle build queue slot; checking again after the current work in {FormatGrowDuration(remaining)}."
                        : "No unlocked idle build queue slot is available; waiting for a queue update.",
                    recommendation.BuildingId, recommendation.NextLevel, remaining);
                ScheduleGrowUp(remaining == 0 ? 30 : remaining >= 3600 ? 3600 : remaining + 3);
                return;
            }

            // If we already sent this exact upgrade and the queue notice has
            // not landed yet, wait instead of sending a duplicate request.
            PendingCityUpgrade? sent;
            lock (_growUpLock)
                sent = _growUpSent;
            if (sent is { } pending && pending.Type == recommendation.BuildingId &&
                pending.Level == recommendation.NextLevel)
            {
                ScheduleGrowUp(10);
                EmitGrowUpState(true, "upgrading",
                    $"Upgrade of {GrowUpBuildingName(recommendation.BuildingId)} to level {recommendation.NextLevel} " +
                    "was sent; waiting for the construction queue…",
                    recommendation.BuildingId, recommendation.NextLevel,
                    fromLevel: recommendation.CurrentLevel,
                    buildingName: GrowUpBuildingName(recommendation.BuildingId));
                return;
            }

            var queueIndex = availableQueueIndex.Value;
            try
            {
                game.Send(Protocol.BuildCityUpgradeRequest(recommendation.BuildingInstanceId));
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or SocketException)
            {
                ScheduleGrowUp(10);
                EmitGrowUpState(true, "waiting",
                    "Could not send the upgrade request; retrying shortly.");
                return;
            }

            lock (_growUpLock)
            {
                _growUpSent = new PendingCityUpgrade(
                    recommendation.BuildingId,
                    recommendation.NextLevel,
                    recommendation.BuildingInstanceId,
                    recommendation.CurrentLevel,
                    queueIndex,
                    recommendation.Rule,
                    Monotonic.Now);
                _growUpUpgradeFailures = 0;
            }

            var bonus = CurrentConstructionBonus();
            var estimated = recommendation.Rule is { } rule
                ? BuffCatalog.EffectiveSeconds(rule.TimeSeconds, bonus)
                : 0UL;
            var bonusText = bonus.UpgradeSpeedPercent > 0 || bonus.FlatSpeedSeconds > 0
                ? $" Estimated {FormatGrowDuration(estimated)} with active buffs " +
                  $"({bonus.UpgradeSpeedPercent:0.#}% faster, -{FormatGrowDuration((ulong)Math.Max(0, bonus.FlatSpeedSeconds))})."
                : estimated > 0
                    ? $" Estimated {FormatGrowDuration(estimated)}."
                    : string.Empty;
            var message =
                $"Upgrading {GrowUpBuildingName(recommendation.BuildingId)} " +
                $"({recommendation.CurrentLevel} → {recommendation.NextLevel}, queue {queueIndex + 1}).{bonusText} " +
                "Alliance help can shorten it further.";
            EmitGrowUpState(true, "upgrading", message,
                recommendation.BuildingId, recommendation.NextLevel, estimated,
                fromLevel: recommendation.CurrentLevel,
                buildingName: GrowUpBuildingName(recommendation.BuildingId));
            ScheduleGrowUp(10);
        }

        /// <summary>
        /// Place a building that is not in the city yet, at level 1, on the
        /// first free tile the placement search finds. The level-1 rule prices
        /// the placement; queue capacity is enforced exactly like upgrades.
        /// A server refusal blacklists that coordinate for this run and the
        /// next pass tries the next tile.
        /// </summary>
        private void TrySendGrowCreate(
            GameClient game,
            CityBuildingRequirement missing,
            CityInfoSnapshot snapshot,
            CityGrowthCatalog catalog,
            CityResourceBalances balances)
        {
            var buildingType = missing.BuildingId;
            var name = GrowUpBuildingName(buildingType);

            var nowUnix = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var availableQueueIndex = snapshot.FirstFreeQueueIndex(nowUnix);
            if (availableQueueIndex is null)
            {
                var nextEnd = snapshot.Works
                    .Where(work => work.EndTime > nowUnix)
                    .Select(work => work.EndTime)
                    .DefaultIfEmpty(0UL)
                    .Min();
                var remaining = nextEnd > nowUnix ? nextEnd - nowUnix : 0UL;
                EmitGrowUpState(true, "waiting_build",
                    remaining > 0
                        ? $"No unlocked idle build queue slot; checking again after the current work in {FormatGrowDuration(remaining)}."
                        : "No unlocked idle build queue slot is available; waiting for a queue update.",
                    buildingType, 1, remaining,
                    buildingName: name);
                ScheduleGrowUp(remaining == 0 ? 30 : remaining >= 3600 ? 3600 : remaining + 3);
                return;
            }

            var rule = catalog.Find(buildingType, 1);
            if (rule is null)
            {
                PauseGrowUpTarget(
                    () => _growUpCityEnabled = false,
                    catalog.HasAmbiguousVariants(buildingType, 1)
                        ? $"{name} (#{buildingType}) level 1 has multiple rule variants; GrowUP will not guess which one applies."
                        : $"No local rule for placing {name} (#{buildingType}) at level 1. " +
                          "Re-extract the city catalog from the current game client.",
                    "blocked");
                return;
            }

            var deficits = rule.Resources
                .GroupBy(requirement => (requirement.Type, requirement.Id))
                .Select(group => new CityResourceDeficit(
                    group.Key.Type,
                    group.Key.Id,
                    group.Aggregate(0UL, (sum, requirement) =>
                        sum > ulong.MaxValue - requirement.Amount ? ulong.MaxValue : sum + requirement.Amount),
                    balances.Get(group.Key.Type, group.Key.Id)))
                .Where(deficit => deficit.Available < deficit.Required)
                .ToArray();
            if (deficits.Length > 0)
            {
                HandleGrowUpResourceShortage(buildingType, 1, name, deficits, catalog);
                return;
            }

            (uint Type, int X, int Y)? sentCreate;
            HashSet<(uint BuildingType, int X, int Y)> rejected;
            lock (_growUpLock)
            {
                sentCreate = _growUpSentCreate;
                rejected = new HashSet<(uint, int, int)>(_growUpRejectedCoords);
            }

            if (sentCreate is { } pending && pending.Type == buildingType)
            {
                ScheduleGrowUp(10);
                EmitGrowUpState(true, "creating",
                    $"Placement of {name} at ({pending.X}, {pending.Y}) was sent; waiting for the construction queue…",
                    buildingType, 1,
                    buildingName: name);
                return;
            }

            var buildingCatalog = GrowUpBuildingCatalog();
            var coord = CityPlacement.FindFreeCoord(
                snapshot.Buildings,
                buildingType,
                buildingCatalog.SizeOf(buildingType),
                buildingCatalog.SizeOf,
                rejected);
            if (coord is null)
            {
                PauseGrowUpTarget(
                    () => _growUpCityEnabled = false,
                    $"No free tile found in the city for {name} (#{buildingType}).",
                    "blocked");
                return;
            }

            var (x, y) = coord.Value;
            var queueIndex = availableQueueIndex.Value;
            try
            {
                game.Send(Protocol.BuildCityCreateBuildingRequest(buildingType, x, y, queueIndex));
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or SocketException)
            {
                ScheduleGrowUp(10);
                EmitGrowUpState(true, "waiting",
                    "Could not send the placement request; retrying shortly.");
                return;
            }

            lock (_growUpLock)
                _growUpSentCreate = (buildingType, x, y);

            var estimated = BuffCatalog.EffectiveSeconds(
                rule.TimeSeconds, CurrentConstructionBonus());
            var message =
                $"Placing new {name} (#{buildingType}) at ({x}, {y}) (queue {queueIndex + 1})." +
                (estimated > 0 ? $" Estimated {FormatGrowDuration(estimated)}." : string.Empty);
            EmitGrowUpState(true, "creating", message,
                buildingType, 1, estimated,
                buildingName: name);
            ScheduleGrowUp(10);
        }

        private void HandleCityCreateBuildingReply(byte[] body)
        {
            CityCreateBuildingReply reply;
            try
            {
                reply = Protocol.ParseCityCreateBuildingReply(body);
            }
            catch (ProtocolError exception)
            {
                Log($"Could not decode the placement reply: {exception.Message}", "warn");
                return;
            }

            var name = GrowUpBuildingName(reply.BuildingType);
            if (reply.ErrorCode == 0)
            {
                lock (_growUpLock)
                    _growUpCreateFailures = 0;
                Log($"The server accepted the placement of {name}.");
                ScheduleGrowUp(10);
                return;
            }

            int failures;
            lock (_growUpLock)
            {
                if (_growUpSentCreate is { } sent && sent.Type == reply.BuildingType)
                {
                    _growUpRejectedCoords.Add((sent.Type, sent.X, sent.Y));
                    Log($"The server refused the tile ({sent.X}, {sent.Y}) for {name} " +
                        $"(error {reply.ErrorCode}); trying the next free tile.", "warn");
                    _growUpSentCreate = null;
                }
                else
                {
                    Log($"The server refused the placement of {name} (error {reply.ErrorCode}).", "warn");
                }

                failures = ++_growUpCreateFailures;
            }

            if (failures >= 10)
            {
                PauseGrowUpTarget(
                    () => _growUpCityEnabled = false,
                    $"The server refused to place {name} {failures} times in a row " +
                    $"(error {reply.ErrorCode}); city upgrades paused instead of retrying forever.",
                    "error");
                return;
            }

            ScheduleGrowUp(2);
        }

        private void HandleCityUpgradeReply(byte[] body)
        {
            CityUpgradeReply reply;
            try
            {
                reply = Protocol.ParseCityUpgradeReply(body);
            }
            catch (ProtocolError exception)
            {
                Log($"Could not decode the upgrade reply: {exception.Message}", "warn");
                return;
            }

            if (reply.ErrorCode == 0)
            {
                PendingCityUpgrade? accepted;
                lock (_growUpLock)
                {
                    _growUpUpgradeFailures = 0;
                    accepted = _growUpSent is { } pending && CityUpgradeReplyMatches(reply.BuildingId, pending)
                        ? pending
                        : null;
                    if (accepted is { } pendingUpgrade)
                        _growUpSent = pendingUpgrade with { AcceptedAt = Monotonic.Now };
                }

                if (accepted is { } upgrade)
                {
                    RecordCityUpgradeHistory(
                        upgrade.BuildingInstanceId,
                        upgrade.Type,
                        upgrade.FromLevel,
                        upgrade.Level,
                        GrowUpBuildingName(upgrade.Type),
                        upgrade.Rule,
                        DateTime.UtcNow);
                }

                var acceptedType = accepted?.Type ?? ResolveCityUpgradeReplyType(reply.BuildingId);
                var acceptedDetails = accepted is { } confirmed
                    ? $" (building instance {confirmed.BuildingInstanceId}, reply id {reply.BuildingId})"
                    : $" (reply id {reply.BuildingId})";
                Log($"The server accepted the upgrade for {GrowUpBuildingName(acceptedType)}{acceptedDetails}.");
                if (!RequestCityInfo(force: true))
                {
                    ScheduleGrowUp(10);
                    EmitGrowUpState(true, "verifying_queue",
                        "The server acknowledged the upgrade, but a queue refresh could not be sent yet.");
                    return;
                }

                ScheduleGrowUp(5);
                EmitGrowUpState(true, "verifying_queue",
                    $"The server acknowledged {GrowUpBuildingName(acceptedType)}; verifying its worker queue entry.");
                return;
            }

            PendingCityUpgrade? rejected;
            int failures;
            lock (_growUpLock)
            {
                rejected = _growUpSent;
                _growUpSent = null;
                failures = ++_growUpUpgradeFailures;
            }
            var attempt = rejected is { } sent && CityUpgradeReplyMatches(reply.BuildingId, sent)
                ? sent
                : null;
            var refusedType = attempt?.Type ?? ResolveCityUpgradeReplyType(reply.BuildingId);
            if (reply.ErrorCode == CityUpgradeFunctionClosedErrorCode)
            {
                var attemptDetails = attempt is { } refused
                    ? $" from level {refused.FromLevel} to {refused.Level} on worker {refused.QueueIndex + 1}"
                    : string.Empty;
                PauseGrowUpTarget(
                    () => _growUpCityEnabled = false,
                    $"The server reports the {GrowUpBuildingName(refusedType)} upgrade function is closed" +
                    $"{attemptDetails} (error {reply.ErrorCode}: Function is closed. Unable to view!). " +
                    "GrowUP city upgrades were paused instead of retrying a server-closed action.",
                    "error");
                return;
            }

            var requestDetails = attempt is { } attempted
                ? $" (level {attempted.FromLevel} to {attempted.Level}, worker {attempted.QueueIndex + 1})"
                : string.Empty;
            Log($"The server refused the upgrade for {GrowUpBuildingName(refusedType)}" +
                $"{requestDetails} (error {reply.ErrorCode}).", "warn");
            if (failures >= 3)
            {
                PauseGrowUpTarget(
                    () => _growUpCityEnabled = false,
                    $"The server refused the upgrade {failures} times in a row " +
                    $"(error {reply.ErrorCode}); city upgrades paused instead of retrying forever.",
                    "error");
                return;
            }

            var retryDelay = Math.Min(120, 15 * (1 << (failures - 1)));
            EmitGrowUpState(true, "retrying",
                $"The server refused the upgrade for {GrowUpBuildingName(refusedType)}" +
                $"{requestDetails} (error {reply.ErrorCode}); retrying in {FormatGrowDuration((ulong)retryDelay)}.");
            ScheduleGrowUp(retryDelay);
        }

        private static bool CityUpgradeReplyMatches(uint replyBuildingId, PendingCityUpgrade pending) =>
            replyBuildingId == pending.BuildingInstanceId || replyBuildingId == pending.Type;

        private uint ResolveCityUpgradeReplyType(uint replyBuildingId)
        {
            lock (_cityGrowthLock)
            {
                var building = _citySnapshot?.Buildings
                    .FirstOrDefault(item => item.Id == replyBuildingId);
                return building?.Type ?? replyBuildingId;
            }
        }

        private void HandleCityBuildingUpdateNotice(byte[] body)
        {
            var building = Protocol.ParseCityBuildingUpdateNotice(body);
            if (building is null)
                return;

            var previousLevel = 0u;
            ulong workStartedAt = 0;
            CityBuildWorkInfo? activeWork = null;
            lock (_cityGrowthLock)
            {
                if (_citySnapshot is { } current)
                {
                    activeWork = current.Works.FirstOrDefault(work => work.BuildingId == building.Id);
                    workStartedAt = activeWork?.StartTime ?? 0;
                    previousLevel = current.Buildings
                        .FirstOrDefault(existing => existing.Id == building.Id)?.Level ?? 0;
                    var buildings = current.Buildings
                        .Where(existing => existing.Id != building.Id)
                        .Append(building)
                        .ToArray();
                    _citySnapshot = new CityInfoSnapshot
                    {
                        Buildings = buildings,
                        Works = current.Works,
                        QueueSlots = current.QueueSlots,
                        CityKnown = current.CityKnown,
                        QueueKnown = current.QueueKnown,
                        SecondQueueOpen = current.SecondQueueOpen,
                        ErrorCode = current.ErrorCode
                    };
                    _growUpSnapshotVersion++;
                }
            }

            if (building.Level > previousLevel)
            {
                _stats.NoteUpgrade(building.Type, previousLevel, building.Level,
                    GrowUpBuildingName(building.Type), DateTime.UtcNow);
                if (previousLevel > 0)
                {
                    var atUtc = workStartedAt > 0 && workStartedAt <= long.MaxValue
                        ? DateTimeOffset.FromUnixTimeSeconds((long)workStartedAt).UtcDateTime
                        : DateTime.UtcNow;
                    RecordCityUpgradeHistory(
                        building.Id,
                        building.Type,
                        previousLevel,
                        building.Level,
                        GrowUpBuildingName(building.Type),
                        FindCityUpgradeRule(building.Type, building.Level),
                        atUtc,
                        activeWork?.Resources);
                }
            }

            if (building.Type == RefineryBuilding.TypeId)
                SetRefineryBuildingKnown(true);

            bool completed = false;
            (uint Type, uint Level)? finished = null;
            bool placed = false;
            lock (_growUpLock)
            {
                if (_growUpSent is { } sent && sent.Type == building.Type && building.Level >= sent.Level)
                {
                    finished = (sent.Type, sent.Level);
                    _growUpSent = null;
                    completed = true;
                }

                if (_growUpSentCreate is { } created && created.Type == building.Type && building.Level >= 1)
                {
                    _growUpSentCreate = null;
                    _growUpCreateFailures = 0;
                    placed = true;
                }
            }

            if (placed)
                Log($"{GrowUpBuildingName(building.Type)} placed at level {building.Level}.");
            if (completed && finished is { } done)
            {
                Log($"{GrowUpBuildingName(done.Type)} reached level {done.Level}.");
                ScheduleGrowUp(1);
            }

            EmitCityQueueState();
        }

        private CityBuildingLevelRule? FindCityUpgradeRule(uint buildingType, uint level)
        {
            try
            {
                return GrowUpCityCatalog().Find(buildingType, level);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException)
            {
                Log($"Could not determine the catalog cost for {GrowUpBuildingName(buildingType)} level {level}: " +
                    $"{exception.Message}", "warn");
                return null;
            }
        }

        private void RecordCityUpgradeHistory(
            ulong buildingInstanceId,
            uint buildingType,
            uint fromLevel,
            uint level,
            string buildingName,
            CityBuildingLevelRule? rule,
            DateTime atUtc,
            IReadOnlyList<CityBuildWorkResource>? serverResources = null)
        {
            IReadOnlyList<CityUpgradeCost> resources = Array.Empty<CityUpgradeCost>();
            var costKnown = false;
            var costSource = "unknown";
            if (serverResources is { Count: > 0 })
            {
                costKnown = true;
                costSource = "server";
                try
                {
                    var catalog = GrowUpCityCatalog();
                    resources = serverResources
                        .GroupBy(resource => (resource.Type, resource.Id))
                        .Select(group => new CityUpgradeCost(
                            group.Key.Type,
                            group.Key.Id,
                            catalog.ResourceName(group.Key.Type, group.Key.Id),
                            group.Aggregate(0UL, (sum, resource) =>
                                sum > ulong.MaxValue - resource.Amount ? ulong.MaxValue : sum + resource.Amount)))
                        .OrderBy(resource => resource.Type)
                        .ThenBy(resource => resource.Id)
                        .ToArray();
                }
                catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException)
                {
                    resources = serverResources
                        .GroupBy(resource => (resource.Type, resource.Id))
                        .Select(group => new CityUpgradeCost(
                            group.Key.Type,
                            group.Key.Id,
                            $"#{group.Key.Id}",
                            group.Aggregate(0UL, (sum, resource) =>
                                sum > ulong.MaxValue - resource.Amount ? ulong.MaxValue : sum + resource.Amount)))
                        .OrderBy(resource => resource.Type)
                        .ThenBy(resource => resource.Id)
                        .ToArray();
                    Log($"Could not resolve names for server-reported resource costs of {buildingName} level {level}: " +
                        $"{exception.Message}", "warn");
                }
            }
            else if (rule is not null)
            {
                try
                {
                    var catalog = GrowUpCityCatalog();
                    resources = rule.Resources
                        .GroupBy(resource => (resource.Type, resource.Id))
                        .Select(group => new CityUpgradeCost(
                            group.Key.Type,
                            group.Key.Id,
                            catalog.ResourceName(group.Key.Type, group.Key.Id),
                            group.Aggregate(0UL, (sum, resource) =>
                                sum > ulong.MaxValue - resource.Amount ? ulong.MaxValue : sum + resource.Amount)))
                        .OrderBy(resource => resource.Type)
                        .ThenBy(resource => resource.Id)
                        .ToArray();
                    costKnown = true;
                    costSource = "catalog";
                }
                catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException)
                {
                    Log($"Could not determine resource costs for {buildingName} level {level}: " +
                        $"{exception.Message}", "warn");
                }
            }

            try
            {
                if (_cityUpgradeHistory.Record(new CityUpgradeHistoryEntry(
                        atUtc.ToUniversalTime(),
                        buildingInstanceId,
                        buildingType,
                        buildingName,
                        fromLevel,
                        level,
                        costKnown,
                        resources)
                    {
                        CostSource = costSource
                    }))
                {
                    EmitAccountStats();
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                               InvalidDataException or JsonException)
            {
                Log($"Could not save city upgrade history for {buildingName}: {exception.Message}", "warn");
            }
        }

        private void RequestKingdomBuffInfo()
        {
            var game = _game;
            if (game is null)
                return;
            try
            {
                game.Send(Protocol.BuildKingdomBuffMainInfoRequest());
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or SocketException)
            {
                // The GrowUP loop refreshes the kingdom buff every ten minutes
                // and the next tick retries.
            }
        }

        private void HandleKingdomBuffReply(byte[] body)
        {
            KingdomBuffInfo info;
            try
            {
                info = Protocol.ParseKingdomBuffMainInfoReply(body);
            }
            catch (ProtocolError exception)
            {
                Log($"Could not decode the kingdom buff info: {exception.Message}", "warn");
                return;
            }

            uint previousId;
            lock (_growUpLock)
            {
                previousId = _kingdomBuff?.BuffId ?? 0;
                _kingdomBuff = info;
            }

            if (info.ErrorCode != 0 || info.BuffId == previousId)
                return;
            if (info.BuffId == 0)
            {
                Log("No kingdom buff is currently active.");
                return;
            }

            var catalog = GrowUpBuffCatalog();
            var title = catalog.FindType(BuffCatalog.BuildingUpgradeSpeedType) is { } type &&
                        catalog.FindBuff((int)info.BuffId) is { } buff && buff.BuffType == type.BuffType
                ? $" ({catalog.TitleOfBuff((int)info.BuffId)})"
                : string.Empty;
            var expiry = info.ExpireTimeSeconds > 0
                ? DateTimeOffset.FromUnixTimeSeconds((long)info.ExpireTimeSeconds).ToLocalTime().ToString("g")
                : "no expiry reported";
            Log($"Kingdom buff #{info.BuffId}{title} is active until {expiry}.");
        }

        /// <summary>The extracted buff definitions, loaded once per account.</summary>
        private BuffCatalog GrowUpBuffCatalog()
        {
            lock (_growUpLock)
                _growUpBuffCatalog ??= BuffCatalog.LoadDefault();
            return _growUpBuffCatalog;
        }

        /// <summary>Building display names/sizes, loaded once per account.</summary>
        private CityBuildingCatalog GrowUpBuildingCatalog()
        {
            lock (_growUpLock)
                _growUpBuildingCatalog ??= CityBuildingCatalog.LoadDefault();
            return _growUpBuildingCatalog;
        }

        private string GrowUpBuildingName(uint buildingType)
        {
            try
            {
                return GrowUpBuildingCatalog().NameOf(buildingType);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException)
            {
                return $"#{buildingType}";
            }
        }

        /// <summary>The extracted personal science catalog, loaded once per account.</summary>
        private ScienceCatalog GrowUpScienceCatalog()
        {
            lock (_growUpLock)
                _growUpScienceCatalog ??= ScienceCatalog.LoadDefault();
            return _growUpScienceCatalog;
        }

        private string GrowUpScienceNameSafe(uint techId)
        {
            try
            {
                return GrowUpScienceCatalog().NameOf(techId);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException)
            {
                return $"#{techId}";
            }
        }

        private CityGrowthCatalog GrowUpCityCatalog()
        {
            lock (_growUpLock)
                _growUpCityCatalog ??= CityGrowthCatalog.LoadDefault();
            return _growUpCityCatalog;
        }

        private void ScheduleGrowUpResearch(double secondsFromNow)
        {
            lock (_growUpLock)
                _growUpResearchNextAt = Monotonic.Now + Math.Max(0, secondsFromNow);
        }

        private void ScheduleGrowUpHero(double secondsFromNow)
        {
            lock (_growUpLock)
                _growUpHeroNextAt = Monotonic.Now + Math.Max(0, secondsFromNow);
        }

        // ---- GrowUP: Research Lab -------------------------------------------
        // The lab researches exactly one technology at a time. The server
        // pushes the full state (AllTechNotice): every tech level plus the
        // current work with its end time. GrowUP waits the work out, collects
        // it with DealResearch, then starts the planner's next technology.

        private void GrowUpResearchTick(GameClient game)
        {
            double nextAt;
            lock (_growUpLock)
                nextAt = _growUpResearchNextAt;
            if (Monotonic.Now < nextAt)
                return;

            CityInfoSnapshot? snapshot;
            lock (_cityGrowthLock)
                snapshot = _citySnapshot;
            PlayerBaseInfo? player;
            lock (_playerLock)
                player = _playerBase;
            if (snapshot is null || player is null)
            {
                ScheduleGrowUpResearch(15);
                EmitGrowUpState(true, "waiting_research", "Waiting for the city state before research…");
                return;
            }

            ScienceCatalog catalog;
            CityGrowthCatalog cityCatalog;
            try
            {
                catalog = GrowUpScienceCatalog();
                cityCatalog = GrowUpCityCatalog();
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException)
            {
                Log($"GrowUP research paused: could not load the science catalog ({exception.Message}).", "warn");
                lock (_growUpLock)
                    _growUpResearchEnabled = false;
                EmitGrowUpState(true, "waiting_research", "Science catalog unavailable; research paused.");
                return;
            }

            Dictionary<uint, uint> techLevels;
            ResearchWorkInfo? work;
            bool known;
            bool dealSent;
            lock (_growUpLock)
            {
                techLevels = new Dictionary<uint, uint>(_techLevels);
                work = _techWork;
                known = _techKnown;
                dealSent = _growUpDealSent;
            }

            if (!known)
            {
                ScheduleGrowUpResearch(15);
                EmitGrowUpState(true, "waiting_research", "Waiting for the server's research state…");
                return;
            }

            var nowUnix = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (work is not null)
            {
                var techName = catalog.NameOf(work.TechId);
                var currentLevel = techLevels.GetValueOrDefault(work.TechId);
                if (work.EndTime > nowUnix)
                {
                    var remaining = work.EndTime - nowUnix;
                    var finishAt = DateTimeOffset.FromUnixTimeSeconds((long)work.EndTime)
                        .ToLocalTime().ToString("g");
                    EmitGrowUpState(true, "researching",
                        $"Researching {techName} to level {currentLevel + 1}; " +
                        $"finishes in {FormatGrowDuration(remaining)} ({finishAt}).",
                        level: currentLevel + 1, techName: techName);
                    ScheduleGrowUpResearch(remaining + 2);
                    return;
                }

                if (!dealSent)
                {
                    try
                    {
                        game.Send(Protocol.BuildDealResearchRequest());
                    }
                    catch (Exception exception) when (exception is IOException or ObjectDisposedException or SocketException)
                    {
                        ScheduleGrowUpResearch(10);
                        EmitGrowUpState(true, "waiting_research",
                            "Could not send the research collect request; retrying shortly.");
                        return;
                    }

                    lock (_growUpLock)
                        _growUpDealSent = true;
                    EmitGrowUpState(true, "researching",
                        $"Collecting finished research: {techName}…",
                        level: currentLevel + 1, techName: techName);
                }

                ScheduleGrowUpResearch(10);
                return;
            }

            var buildingLevels = snapshot.Buildings
                .GroupBy(building => building.Type)
                .ToDictionary(group => group.Key, group => group.Max(building => building.Level));
            var balances = new CityResourceBalances(player.Food, player.Wood, player.Steel, player.Oil);
            var recommendation = SciencePlanner.RecommendNext(catalog, techLevels, buildingLevels, balances);
            switch (recommendation.Status)
            {
                case "ready":
                {
                    uint sentTech;
                    double sentAt;
                    lock (_growUpLock)
                    {
                        sentTech = _growUpResearchSentTech;
                        sentAt = _growUpResearchSentAt;
                    }

                    if (sentTech == recommendation.TechId && Monotonic.Now - sentAt < 60)
                    {
                        // Sent moments ago and the work notice has not landed
                        // yet: wait instead of starting the same research twice.
                        ScheduleGrowUpResearch(10);
                        return;
                    }

                    var rule = recommendation.Rule!;
                    var techName = catalog.NameOf(recommendation.TechId);
                    try
                    {
                        game.Send(Protocol.BuildResearchRequest(recommendation.TechId));
                    }
                    catch (Exception exception) when (exception is IOException or ObjectDisposedException or SocketException)
                    {
                        ScheduleGrowUpResearch(10);
                        EmitGrowUpState(true, "waiting_research",
                            "Could not send the research request; retrying shortly.");
                        return;
                    }

                    lock (_growUpLock)
                    {
                        _growUpResearchSentTech = recommendation.TechId;
                        _growUpResearchSentAt = Monotonic.Now;
                        _growUpResearchSentSeconds = rule.TimeSeconds;
                    }

                    var costs = string.Join(", ", rule.Resources.Select(resource =>
                        $"{cityCatalog.ResourceName(resource.Type, resource.Id)} {resource.Amount:N0}"));
                    var message =
                        $"Researching {techName} {recommendation.CurrentLevel} → {recommendation.NextLevel}" +
                        (costs.Length > 0 ? $" (cost: {costs})" : string.Empty) +
                        $" (~{FormatGrowDuration(rule.TimeSeconds)}).";
                    EmitGrowUpState(true, "researching", message,
                        level: recommendation.NextLevel, techName: techName);
                    ScheduleGrowUpResearch(10);
                    break;
                }
                case "resources":
                {
                    var deficits = string.Join(", ", recommendation.ResourceDeficits.Select(deficit =>
                        $"{cityCatalog.ResourceName(deficit.ResourceType, deficit.ResourceId)} " +
                        $"{deficit.Available:N0}/{deficit.Required:N0}"));
                    EmitGrowUpState(true, "waiting_research",
                        $"Waiting for resources to research {catalog.NameOf(recommendation.TechId)} " +
                        $"to level {recommendation.NextLevel}: {deficits}.",
                        level: recommendation.NextLevel,
                        techName: catalog.NameOf(recommendation.TechId));
                    ScheduleGrowUpResearch(60);
                    break;
                }
                case "building_level":
                {
                    var (buildingId, required, current) = recommendation.MissingBuildingLevel!.Value;
                    EmitGrowUpState(true, "waiting_research",
                        $"{catalog.NameOf(recommendation.TechId)} needs {GrowUpBuildingName(buildingId)} " +
                        $"level {required} (now {current}).",
                        level: recommendation.NextLevel,
                        techName: catalog.NameOf(recommendation.TechId));
                    ScheduleGrowUpResearch(60);
                    break;
                }
                case "prerequisite":
                {
                    var (requiredId, requiredLevel, requiredCurrent) = recommendation.MissingPrerequisite!.Value;
                    EmitGrowUpState(true, "waiting_research",
                        $"{catalog.NameOf(recommendation.TechId)} needs {catalog.NameOf(requiredId)} " +
                        $"level {requiredLevel} (now {requiredCurrent}).",
                        level: recommendation.NextLevel,
                        techName: catalog.NameOf(recommendation.TechId));
                    ScheduleGrowUpResearch(60);
                    break;
                }
                case "missing_rule":
                {
                    Log($"GrowUP research paused: no local rule for " +
                        $"{catalog.NameOf(recommendation.TechId)} level {recommendation.NextLevel}.", "warn");
                    lock (_growUpLock)
                        _growUpResearchEnabled = false;
                    EmitGrowUpState(true, "waiting_research",
                        "A research rule is missing from the local catalog; research paused (re-run Update Client).");
                    break;
                }
                default:
                {
                    Log($"GrowUP: all {catalog.Technologies.Count} research technologies are complete.");
                    lock (_growUpLock)
                        _growUpResearchEnabled = false;
                    EmitGrowUpState(true, "done",
                        $"All research complete ({catalog.Technologies.Count} technologies).");
                    break;
                }
            }
        }

        private void HandleAllTechNotice(byte[] body)
        {
            TechSnapshot snapshot;
            try
            {
                snapshot = Protocol.ParseAllTechNotice(body);
            }
            catch (ProtocolError exception)
            {
                Log($"Could not decode the research state: {exception.Message}", "warn");
                return;
            }

            var previous = new Dictionary<uint, uint>();
            lock (_growUpLock)
            {
                previous = new Dictionary<uint, uint>(_techLevels);
                _techLevels.Clear();
                foreach (var info in snapshot.Infos)
                    _techLevels[info.TechId] = info.Level;
                _techWork = snapshot.Work is { TechId: not 0 } researchWork ? researchWork : null;
                _techKnown = true;
                if (_techWork is null)
                    _growUpDealSent = false;
                _growUpResearchFailures = 0;
                _growUpResearchNextAt = Monotonic.Now;
            }

            foreach (var info in snapshot.Infos)
            {
                var fromLevel = previous.GetValueOrDefault(info.TechId);
                if (info.Level > fromLevel)
                {
                    _stats.NoteResearchUpgrade(info.TechId, fromLevel, info.Level,
                        GrowUpScienceNameSafe(info.TechId), DateTime.UtcNow);
                }
            }
        }

        private void HandleResearchReply(byte[] body)
        {
            int errorCode;
            try
            {
                errorCode = Protocol.ParseResearchReply(body);
            }
            catch (ProtocolError exception)
            {
                Log($"Could not decode the research reply: {exception.Message}", "warn");
                return;
            }

            uint sentTech;
            lock (_growUpLock)
                sentTech = _growUpResearchSentTech;
            var name = sentTech != 0 ? GrowUpScienceNameSafe(sentTech) : "research";
            if (errorCode == 0)
            {
                lock (_growUpLock)
                {
                    _growUpResearchFailures = 0;
                    // Until the authoritative tech notice lands, track the
                    // started work locally with the catalog's duration so the
                    // tick waits (and later collects) instead of re-sending.
                    if (sentTech != 0)
                    {
                        var nowUnix = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                        _techWork = new ResearchWorkInfo(
                            sentTech, nowUnix, nowUnix + _growUpResearchSentSeconds, _growUpResearchSentSeconds);
                        _techKnown = true;
                    }
                }

                Log($"The server accepted research: {name}.");
                ScheduleGrowUpResearch(5);
                return;
            }

            int failures;
            lock (_growUpLock)
            {
                if (sentTech != 0 && _techWork?.TechId == sentTech)
                    _techWork = null;
                _growUpResearchSentTech = 0;
                failures = ++_growUpResearchFailures;
            }
            Log($"The server refused to start research ({name}, error {errorCode}).", "warn");
            if (failures >= 3)
            {
                lock (_growUpLock)
                    _growUpResearchEnabled = false;
                var message = $"The server refused to start research {failures} times in a row " +
                              $"(error {errorCode}); research paused, other GrowUP targets continue.";
                Log(message, "warn");
                EmitGrowUpState(true, "waiting_research", message);
                return;
            }

            ScheduleGrowUpResearch(Math.Min(120, 15 * (1 << (failures - 1))));
        }

        private void HandleDealResearchReply(byte[] body)
        {
            DealResearchReply reply;
            try
            {
                reply = Protocol.ParseDealResearchReply(body);
            }
            catch (ProtocolError exception)
            {
                Log($"Could not decode the research collect reply: {exception.Message}", "warn");
                return;
            }

            var previousLevel = 0u;
            lock (_growUpLock)
            {
                _growUpDealSent = false;
                if (reply.Info is { } info)
                {
                    previousLevel = _techLevels.GetValueOrDefault(info.TechId);
                    _techLevels[info.TechId] = info.Level;
                    if (_techWork?.TechId == info.TechId)
                        _techWork = null;
                }
            }

            if (reply.ErrorCode == 0)
            {
                lock (_growUpLock)
                    _growUpResearchFailures = 0;
                if (reply.Info is { } info)
                {
                    var name = GrowUpScienceNameSafe(info.TechId);
                    _stats.NoteResearchUpgrade(info.TechId, previousLevel, info.Level, name, DateTime.UtcNow);
                    Log($"Research collected: {name} reached level {info.Level}.");
                }

                ScheduleGrowUpResearch(1);
                return;
            }

            int failures;
            lock (_growUpLock)
                failures = ++_growUpResearchFailures;
            var techName = reply.Info is { } failed ? GrowUpScienceNameSafe(failed.TechId) : "research";
            Log($"The server refused the research collect ({techName}, error {reply.ErrorCode}).", "warn");
            if (failures >= 3)
            {
                lock (_growUpLock)
                    _growUpResearchEnabled = false;
                var message = $"The server refused the research collect {failures} times in a row " +
                              $"(error {reply.ErrorCode}); research paused, other GrowUP targets continue.";
                Log(message, "warn");
                EmitGrowUpState(true, "waiting_research", message);
                return;
            }

            ScheduleGrowUpResearch(Math.Min(120, 15 * (1 << (failures - 1))));
        }

        // ---- GrowUP: hero EXP ------------------------------------------------
        // Feeds Battle Manual items to roster heroes one at a time (smallest
        // manual first, generic manuals before hero-specific ones), waiting
        // for both the item-use reply and a positive hero-state change before
        // continuing, so a stale notice cannot trigger a duplicate manual.

        private void GrowUpHeroTick(GameClient game)
        {
            double nextAt;
            PendingHeroExpUse? pending;
            lock (_growUpLock)
            {
                nextAt = _growUpHeroNextAt;
                pending = _growUpHeroPending;
            }

            var now = Monotonic.Now;
            if (pending is { } awaited)
            {
                if (now - awaited.SentAt < 15)
                    return;
                PendingHeroExpUse timedOut;
                lock (_growUpLock)
                {
                    if (_growUpHeroPending is not { } current ||
                        current.HeroId != awaited.HeroId ||
                        current.ItemId != awaited.ItemId ||
                        current.SentAt != awaited.SentAt)
                        return;
                    timedOut = current;
                    _growUpHeroPending = null;
                }

                var timedOutName = GrowUpHeroName(timedOut.HeroId);
                var useAcknowledged = timedOut.UseAcknowledged;
                var message = useAcknowledged
                    ? $"The server accepted the EXP manual for {timedOutName}, but no hero update arrived. " +
                      "Hero upgrades paused to avoid using another manual before the hero state is confirmed."
                    : timedOut.HeroUpdateConfirmed
                        ? $"The hero state changed after the EXP manual for {timedOutName}, but no item-use reply arrived. " +
                          "Hero upgrades paused because the item may have been consumed."
                        : $"No item-use reply or hero update arrived after using an EXP manual on {timedOutName}. " +
                          "Hero upgrades paused because the item may have been consumed; it will not retry automatically.";
                MarkGrowUpHeroStateUnknown();
                PauseGrowUpTarget(() => _growUpHeroesEnabled = false, message, "error");
                return;
            }

            if (now < nextAt)
                return;

            HeroRecord[] roster;
            bool rosterKnown;
            lock (_bountyLock)
            {
                roster = _heroes.ToArray();
                rosterKnown = _heroRosterKnown;
            }
            HashSet<ulong> serverRejectedHeroes;
            lock (_growUpLock)
                serverRejectedHeroes = new HashSet<ulong>(_growUpHeroNotOwned);
            if (!rosterKnown || roster.Length == 0)
            {
                ScheduleGrowUpHero(15);
                EmitGrowUpState(true, "waiting_heroes", "Waiting for the hero roster…");
                return;
            }

            bool bagKnown;
            Dictionary<uint, ulong> bag;
            lock (_itemLock)
            {
                bagKnown = _bagKnown;
                bag = new Dictionary<uint, ulong>(_bagItems);
            }

            if (!bagKnown)
            {
                ScheduleGrowUpHero(15);
                EmitGrowUpState(true, "waiting_heroes", "Waiting for the bag contents…");
                return;
            }

            var manuals = ItemCatalog.HeroExpItems()
                .Where(manual => bag.GetValueOrDefault(manual.Id) > 0)
                .ToArray();
            if (manuals.Length == 0)
            {
                ScheduleGrowUpHero(30);
                EmitGrowUpState(true, "waiting_heroes", "No hero EXP manuals are in the bag.");
                return;
            }

            var selection = GrowUpHeroPlanner.SelectNext(roster, manuals, bag, serverRejectedHeroes);
            if (selection is null)
            {
                ScheduleGrowUpHero(60);
                EmitGrowUpState(true, "waiting_heroes",
                    "No available EXP manual matches an eligible hero; GrowUP is waiting.");
                return;
            }

            var hero = selection.Hero;
            var manual = selection.Manual;
            var heroName = GrowUpHeroName(hero.Id);
            var bagCountBefore = bag.GetValueOrDefault(manual.Id);
            lock (_growUpLock)
            {
                _growUpHeroPending = new PendingHeroExpUse(
                    hero.Id, manual.Id, hero.Level, hero.Exp, bagCountBefore, now);
            }

            try
            {
                game.Send(Protocol.BuildItemUseRequest(manual.Id, 1, [hero.Id]));
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException
                                               or SocketException or InvalidOperationException)
            {
                lock (_growUpLock)
                {
                    if (_growUpHeroPending is { } pendingSend &&
                        pendingSend.HeroId == hero.Id &&
                        pendingSend.ItemId == manual.Id &&
                        pendingSend.SentAt == now)
                    {
                        _growUpHeroPending = null;
                    }
                }

                PauseGrowUpTarget(
                    () => _growUpHeroesEnabled = false,
                    $"Could not confirm sending the EXP manual to {heroName}; hero upgrades paused to avoid retrying an ambiguous request.",
                    "error");
                MarkGrowUpHeroStateUnknown();
                return;
            }

            EmitGrowUpState(true, "hero_upgrading",
                $"Feeding {manual.Name} to {heroName} (level {hero.Level})…",
                heroName: heroName);
            ScheduleGrowUpHero(2.5);
        }

        private string GrowUpHeroName(ulong heroId) =>
            FarmNameBook.Hero(heroId) is { Length: > 0 } name ? name : $"#{heroId}";

        private void MarkGrowUpHeroStateUnknown()
        {
            lock (_growUpLock)
            {
                _growUpHeroStateUnknown = true;
                _growUpHeroBagRefreshSeen = false;
                _growUpHeroRosterRefreshSeen = false;
            }
        }

        private void MarkGrowUpHeroBagRefresh()
        {
            bool resolved;
            lock (_growUpLock)
            {
                if (!_growUpHeroStateUnknown)
                    return;
                _growUpHeroBagRefreshSeen = true;
                resolved = _growUpHeroRosterRefreshSeen;
                if (resolved)
                    _growUpHeroStateUnknown = false;
            }

            if (resolved)
                Log("Fresh hero-roster and bag snapshots reconciled the previous uncertain EXP-item use.");
        }

        private void MarkGrowUpHeroRosterRefresh()
        {
            bool resolved;
            lock (_growUpLock)
            {
                if (!_growUpHeroStateUnknown)
                    return;
                _growUpHeroRosterRefreshSeen = true;
                resolved = _growUpHeroBagRefreshSeen;
                if (resolved)
                    _growUpHeroStateUnknown = false;
            }

            if (resolved)
                Log("Fresh hero-roster and bag snapshots reconciled the previous uncertain EXP-item use.");
        }

        private void HandleUpdateHeroNotice(byte[] body)
        {
            HeroRecord? hero;
            try
            {
                hero = Protocol.ParseUpdateHeroNotice(body);
            }
            catch (ProtocolError exception)
            {
                Log($"Could not decode the hero update: {exception.Message}", "warn");
                return;
            }

            if (hero is null)
                return;

            Log($"Hero notice: hero {hero.Id} level {hero.Level} star {hero.Star} EXP {hero.Exp:N0}.", "debug");
            HeroRecord? previous;
            lock (_bountyLock)
                previous = _heroes.FirstOrDefault(candidate => candidate.Id == hero.Id);
            StoreHeroes([hero]);

            ConfirmGrowUpHeroUpdate(hero, previous?.Level);
        }

        private void HandleHeroAttrNotice(byte[] body)
        {
            HeroAttributeUpdate? update;
            try
            {
                update = Protocol.ParseHeroAttrNotice(body);
            }
            catch (ProtocolError exception)
            {
                Log($"Could not decode the hero attribute update: {exception.Message}", "warn");
                return;
            }

            if (update is null || update.Attribute is not (1 or 2 or 3))
                return;

            HeroRecord? current;
            lock (_bountyLock)
                current = _heroes.FirstOrDefault(hero => hero.Id == update.HeroId);
            if (current is null)
                return;

            var hero = new HeroRecord
            {
                Id = current.Id,
                Level = update.Attribute == 1 ? update.Value : current.Level,
                Star = update.Attribute == 2 ? update.Value : current.Star,
                Exp = update.Attribute == 3 ? update.Value : current.Exp,
                Awakened = current.Awakened
            };
            StoreHeroes([hero]);
            Log($"Hero attribute notice: hero {hero.Id} attribute {update.Attribute} = {update.Value}.", "debug");

            if (update.Attribute is 1 or 3)
                ConfirmGrowUpHeroUpdate(hero, current.Level);
        }

        private void ConfirmGrowUpHeroUpdate(HeroRecord hero, ulong? previousLevel)
        {
            PendingHeroExpUse? pending = null;
            var completed = false;
            lock (_growUpLock)
            {
                if (_growUpHeroPending is { } awaited &&
                    awaited.HeroId == hero.Id &&
                    (hero.Level > awaited.LevelBefore || hero.Exp > awaited.ExpBefore))
                {
                    pending = awaited with { HeroUpdateConfirmed = true };
                    completed = GrowUpHeroPlanner.IsConfirmed(
                        pending.UseAcknowledged, pending.HeroUpdateConfirmed);
                    if (completed)
                    {
                        _growUpHeroPending = null;
                        _growUpHeroFailures.Remove(hero.Id);
                    }
                    else
                    {
                        _growUpHeroPending = pending;
                    }
                }
            }

            var heroName = GrowUpHeroName(hero.Id);
            var levelBefore = pending?.LevelBefore ?? previousLevel;
            if (levelBefore is { } previous && hero.Level > previous)
            {
                _stats.NoteHeroUpgrade(hero.Id, (uint)previous, (uint)hero.Level,
                    heroName, DateTime.UtcNow);
                Log($"Hero level up: {heroName} {previous} → {hero.Level} (EXP {hero.Exp:N0}).");
            }

            if (pending is not { } confirmed || !completed)
                return;

            Log($"EXP fed to {heroName}: EXP {confirmed.ExpBefore:N0} → {hero.Exp:N0} (level {hero.Level}).");
            ScheduleGrowUpHero(1);
        }

        /// <summary>
        /// Construction bonus from the buffs we can observe for this account
        /// right now (the active kingdom buff). Item/research speedups are
        /// applied by the server itself and show up in the queue EndTime, so
        /// they need no client-side accounting.
        /// </summary>
        private ConstructionBuffBonus CurrentConstructionBonus()
        {
            KingdomBuffInfo? kingdom;
            lock (_growUpLock)
                kingdom = _kingdomBuff;
            if (kingdom is null || kingdom.BuffId == 0)
                return ConstructionBuffBonus.None;
            var nowUnix = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (kingdom.ExpireTimeSeconds > 0 && kingdom.ExpireTimeSeconds <= nowUnix)
                return ConstructionBuffBonus.None;
            return GrowUpBuffCatalog().ConstructionBonus([(int)kingdom.BuffId]);
        }

        private void ScheduleGrowUp(double secondsFromNow)
        {
            lock (_growUpLock)
                _growUpNextActionAt = Monotonic.Now + Math.Max(0, secondsFromNow);
        }

        private void EmitGrowUpState(
            bool enabled,
            string status,
            string message,
            uint buildingType = 0,
            uint level = 0,
            ulong etaSeconds = 0,
            uint fromLevel = 0,
            string buildingName = "",
            string techName = "",
            string heroName = "")
        {
            var key = $"{enabled}|{status}|{message}|{buildingType}|{level}|{etaSeconds}|{fromLevel}|{buildingName}|{techName}|{heroName}";
            lock (_growUpLock)
            {
                if (key == _growUpLastStatusKey)
                    return;
                _growUpLastStatusKey = key;
            }

            var bonus = CurrentConstructionBonus();
            KingdomBuffInfo? kingdom;
            lock (_growUpLock)
                kingdom = _kingdomBuff;
            _emit("growup_state", Id, new JsonObject
            {
                ["enabled"] = enabled,
                ["status"] = status,
                ["message"] = message,
                ["building_type"] = buildingType,
                ["level"] = level,
                ["from_level"] = fromLevel,
                ["building_name"] = buildingName,
                ["tech_name"] = techName,
                ["hero_name"] = heroName,
                ["eta_seconds"] = etaSeconds,
                ["kingdom_buff_id"] = kingdom?.BuffId ?? 0,
                ["buff_upgrade_percent"] = bonus.UpgradeSpeedPercent,
                ["buff_flat_seconds"] = bonus.FlatSpeedSeconds
            });
        }

        private static string FormatGrowDuration(ulong seconds)
        {
            if (seconds >= 86400)
                return $"{seconds / 86400}d {(seconds % 86400) / 3600}h";
            if (seconds >= 3600)
                return $"{seconds / 3600}h {(seconds % 3600) / 60}m";
            if (seconds >= 60)
                return $"{seconds / 60}m {seconds % 60}s";
            return $"{seconds}s";
        }

        private void EmitTransportInfo()
        {
            WorldCastle[] castles;
            uint level;
            bool known;
            lock (_transportLock)
            {
                castles = _castles.Values.ToArray();
                level = _tradingPostLevel;
                known = _tradingPostKnown;
            }

            ulong food = 0, wood = 0, steel = 0, oil = 0;
            string playerName = string.Empty;
            lock (_playerLock)
            {
                if (_playerBase is { } player)
                {
                    food = player.Food;
                    wood = player.Wood;
                    steel = player.Steel;
                    oil = player.Oil;
                    playerName = player.Name;
                }
            }

            var roster = new JsonArray();
            foreach (var castle in castles
                         .OrderBy(castle => castle.PlayerName, StringComparer.OrdinalIgnoreCase)
                         .ThenBy(castle => castle.PlayerId))
            {
                roster.Add(new JsonObject
                {
                    ["player_id"] = JsonValue.Create(castle.PlayerId),
                    ["entity_id"] = JsonValue.Create(castle.EntityId),
                    ["name"] = castle.PlayerName,
                    ["guild"] = castle.GuildShortName
                });
            }

            var row = TradingPostLevels.Find(level);
            _emit("transport_info", Id, new JsonObject
            {
                ["known"] = known,
                ["connected"] = _game is not null,
                ["level"] = level,
                ["player_name"] = playerName,
                ["food"] = JsonValue.Create(food),
                ["wood"] = JsonValue.Create(wood),
                ["steel"] = JsonValue.Create(steel),
                ["oil"] = JsonValue.Create(oil),
                ["per_send"] = JsonValue.Create(row?.TradingLoad ?? 0),
                ["daily_supply"] = JsonValue.Create(row?.DeliveryLoad ?? 0),
                ["daily_receive"] = JsonValue.Create(row?.ReceivingLoad ?? 0),
                ["tax_permille"] = row?.TradingTax ?? 0,
                ["speed_permille"] = row?.TransportationSpeed ?? 0,
                ["targets"] = roster
            });
        }

        /// <summary>
        /// Asks the game what this account and the receiver already moved today
        /// and which Trading Post level each of them has (0x2A6E).
        /// </summary>
        private void RequestTransportCapacity(ulong? targetId)
        {
            var game = _game;
            if (game is null)
            {
                EmitTransportFailure("offline", targetId ?? 0, "Connect this account before asking for its Trading Post limits.");
                return;
            }

            if (targetId is null or 0)
            {
                EmitTransportFailure("bad_target", 0, "Enter the Commander ID of the receiver first.");
                return;
            }

            RequestCityInfo();
            _capacityQueryTarget = targetId.Value;
            try
            {
                game.Send(Protocol.BuildCarriageCapacityRequest(targetId.Value));
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException
                                               or SocketException or InvalidOperationException)
            {
                EmitTransportFailure("send_failed", targetId.Value,
                    $"The Trading Post request could not be sent: {exception.Message}");
                return;
            }

            Log($"Checking the Trading Post limits between this account and Commander {targetId.Value}.");
        }

        /// <summary>One transport truck: the server builds the march and answers 0x2A6D.</summary>
        private void SendTransport(ulong? targetId, uint? subType, ulong? amount)
        {
            var game = _game;
            if (game is null)
            {
                EmitTransportFailure("offline", targetId ?? 0, "Connect this account before sending resources.");
                return;
            }

            if (targetId is null or 0)
            {
                EmitTransportFailure("bad_target", 0, "Enter the Commander ID of the receiver first.");
                return;
            }

            if (amount is null or 0)
            {
                EmitTransportFailure("bad_amount", targetId.Value, "Choose how many resources to send.");
                return;
            }

            var resource = subType ?? Protocol.FoodSubType;
            if (resource != Protocol.FoodSubType && resource != Protocol.WoodSubType
                && resource != Protocol.SteelSubType && resource != Protocol.OilSubType)
            {
                EmitTransportFailure("bad_resource", targetId.Value, "That resource cannot be transported.");
                return;
            }

            uint level;
            WorldCastle? goal;
            lock (_transportLock)
            {
                level = _tradingPostLevel;
                _castles.TryGetValue(targetId.Value, out goal);
            }

            if (_tradingPostKnown && level == 0)
            {
                EmitTransportFailure("no_trading_post", targetId.Value,
                    "You have not built a Trading Post yet, so this account cannot supply resources.");
                return;
            }

            if (goal is null)
            {
                EmitTransportFailure("target_not_found", targetId.Value,
                    $"Commander {targetId.Value} is not among the castles this session loaded. " +
                    "Open the map around the receiver once so the client knows their castle.");
                return;
            }

            PlayerBaseInfo? baseInfo;
            lock (_playerLock)
                baseInfo = _playerBase;
            ulong farmPlayerId;
            lock (_farmLock)
                farmPlayerId = _farmPlayerId;
            if (targetId.Value == farmPlayerId || baseInfo?.PlayerId == targetId.Value)
            {
                EmitTransportFailure("self_target", targetId.Value,
                    "This account cannot transport resources to itself.");
                return;
            }

            if (baseInfo is not null)
            {
                var balance =
                    resource == Protocol.FoodSubType ? baseInfo.Food :
                    resource == Protocol.WoodSubType ? baseInfo.Wood :
                    resource == Protocol.SteelSubType ? baseInfo.Steel :
                    resource == Protocol.OilSubType ? baseInfo.Oil :
                    ulong.MaxValue;
                if (amount.Value > balance)
                {
                    EmitTransportFailure("insufficient_balance", targetId.Value,
                        $"This account holds only {balance:N0} of that resource.");
                    return;
                }
            }

            var row = TradingPostLevels.Find(level);
            if (row is null)
            {
                if (!_tradingPostKnown)
                {
                    RequestCityInfo(force: true);
                    EmitTransportFailure("city_unknown", targetId.Value,
                        "The Trading Post level of this account is not known yet; try again in a moment.");
                }
                else
                {
                    EmitTransportFailure("unknown_level", targetId.Value,
                        $"Trading Post level {level} has no known transport limits.");
                }

                return;
            }

            if (amount.Value > row.TradingLoad)
            {
                EmitTransportFailure("over_capacity", targetId.Value,
                    $"One transport carries at most {row.TradingLoad:N0}; this account has Trading Post level {level}.");
                return;
            }

            var pendingCarriage = (targetId.Value, resource, amount.Value, goal.EntityId);
            lock (_carriageLock)
                _carriagePending.Enqueue(pendingCarriage);

            try
            {
                game.Send(Protocol.BuildCreateCarriageRequest(0, 0, goal.EntityId, resource, amount.Value));
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException
                                               or SocketException or InvalidOperationException)
            {
                lock (_carriageLock)
                {
                    var kept = _carriagePending.Where(item => item != pendingCarriage).ToList();
                    _carriagePending.Clear();
                    foreach (var item in kept)
                        _carriagePending.Enqueue(item);
                }

                EmitTransportFailure("send_failed", targetId.Value,
                    $"The transport could not be sent: {exception.Message}");
                return;
            }

            Log($"Sending {amount.Value:N0} to {goal.PlayerName} (Commander {goal.PlayerId}).");
        }

        private void SetAutoFarmPlan(JsonElement? farmPlanElement)
        {
            if (farmPlanElement is null || farmPlanElement.Value.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("Auto Farm plan is missing.");

            var plan = farmPlanElement.Value.Deserialize<AutoFarmPlanPayload>(
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (plan is null || plan.Slots is null || plan.Slots.Any(slot => slot is null) ||
                plan.SlotLimit > 5 || plan.Slots.Count > 5)
                throw new ArgumentException("Auto Farm plan is invalid.");
            if (plan.Slots.Select(slot => slot.Index).Distinct().Count() != plan.Slots.Count)
                throw new ArgumentException("Auto Farm plan contains duplicate slot indexes.");
            if (plan.Enabled && !plan.Slots.Any(slot => slot.Enabled))
                throw new ArgumentException("Enable at least one Auto Farm slot.");

            // A slot participates only when its composition is complete; the
            // panel leaves untouched slots half-empty and they are skipped
            // silently instead of raising errors.
            foreach (var slot in plan.Slots.Where(slot => slot.Enabled))
            {
                if (slot.Index < 0 || slot.Index >= plan.SlotLimit ||
                    slot.Resource is < 1 or > 4 ||
                    slot.NodeLevel == 0 ||
                    slot.NodeLevel > FarmCatalog.MaxNodeLevel(slot.Resource) ||
                    slot.Hero1 == 0 || slot.Hero1 == slot.Hero2 && slot.Hero2 != 0 ||
                    slot.TroopId == 0 || slot.TroopCount == 0 || slot.TroopCount > uint.MaxValue ||
                    slot.TargetPercent is < 10 or > 100)
                {
                    slot.Enabled = false;
                    Log($"Auto Farm slot {slot.Index + 1} has no complete formation (hero/troops); it is skipped.", "debug");
                }
            }

            // A hero can lead one march at a time (the server rejects the second
            // with error 5017), so two enabled slots must not plan the same hero.
            var heroOwners = new Dictionary<ulong, int>();
            foreach (var slot in plan.Slots.Where(slot => slot.Enabled))
            {
                foreach (var hero in new[] { slot.Hero1, slot.Hero2 })
                {
                    if (hero == 0)
                        continue;
                    if (heroOwners.TryGetValue(hero, out var other))
                        throw new ArgumentException(
                            $"Auto Farm slots {other + 1} and {slot.Index + 1} share hero {hero}; a hero can lead only one march.");
                    heroOwners[hero] = slot.Index;
                }
            }

            // Auto Farm and Auto Bounty cannot run together (different maps,
            // same heroes/troops): starting the farm turns Bounty off first,
            // releasing its claimed formation back to the farm. The reverse
            // switch lives in SetBountyAuto.
            if (plan.Enabled && _bountyAuto)
            {
                SetBountyAuto(false);
                Log("Auto Bounty stopped because Auto Farm was turned on (the two use different maps); " +
                    "its heroes/troops are released to the farm.", "warn");
            }

            bool planWasRunning;
            lock (_farmLock)
            {
                planWasRunning = _farmPlan is { Enabled: true };
                _farmPlan = plan;
                // Only a fresh Start re-arms recalled slots. The panel re-sends
                // the whole plan on every edit of a running farm, and that must
                // not send recalled troops back out behind the user's back.
                if (FarmRecallPolicy.RearmsRecalledSlots(planWasRunning, plan.Enabled))
                    _farmRecalledSlots.Clear();
                _farmVehicleDisabledSlots.Clear();
                // And a fresh plan restarts the human simulator's clock.
                _farmHumanSimDispatchAt.Clear();
            }

            // Turning the farm (or only Auto Disconnect) off cancels any
            // pending auto-reconnect: the account stays as the user left it.
            if (!plan.Enabled || !plan.AutoDisconnectNextFarm)
                CancelFarmAutoCycle();

            _farmWorkerStop = !plan.Enabled;
            _farmWake.Set();
            if (!plan.Enabled)
            {
                // Stopping a running farm brings every out march home: the
                // recall is issued for all active slots at once and never
                // waited on — the troops walk home on the server's time
                // while the account stays stopped.
                if (planWasRunning)
                    RecallAllFarmMarchesOnStop();
                EmitAutoFarmStatus("stopped");
                return;
            }

            EnsureFarmWorker();
            EmitAutoFarmStatus("started");
        }

        /// <summary>
        /// Start the farm worker thread if it is not running. The stop flag is
        /// cleared first; a worker in its exit window gets a brief chance to
        /// notice it and is only replaced when it actually exited.
        /// </summary>
        private void EnsureFarmWorker()
        {
            if (_shutdown)
            {
                _farmWorkerStop = true;
                return;
            }

            _farmWorkerStop = false;
            if (_farmWorker is { IsAlive: true } existingWorker)
            {
                existingWorker.Join(250);
                if (existingWorker.IsAlive)
                    return;
            }

            if (_farmWorker is null || !_farmWorker.IsAlive)
            {
                _farmWorker = new Thread(AutoFarmLoop)
                {
                    IsBackground = true,
                    Name = $"auto-farm-{Id}"
                };
                _farmWorker.Start();
            }
        }

        private void AutoFarmLoop()
        {
            var mapRefreshRequired = true;
            while (!_farmWorkerStop)
            {
                AutoFarmPlanPayload? plan;
                lock (_farmLock)
                    plan = _farmPlan;

                var game = _game;
                if (plan is { Enabled: true } && game is not null)
                {
                    try
                    {
                        if (mapRefreshRequired ||
                            DateTime.UtcNow - _farmLastMapRequestUtc >= TimeSpan.FromSeconds(60))
                        {
                            // Back off harder when the server actively rejects the
                            // refresh: do not re-request every 15 seconds.
                            if (_farmLastMapRejectionUtc != DateTime.MinValue &&
                                DateTime.UtcNow - _farmLastMapRejectionUtc < TimeSpan.FromSeconds(30))
                            {
                                _farmWake.Reset();
                                _farmWake.WaitOne(TimeSpan.FromSeconds(15));
                                continue;
                            }

                            if (!RequestFarmMap(game))
                            {
                                mapRefreshRequired = true;
                                if (_farmWorkerStop)
                                    break;
                                _farmWake.Reset();
                                _farmWake.WaitOne(TimeSpan.FromSeconds(
                                    _farmLastMapRejectionUtc != DateTime.MinValue ? 45 : 15));
                                continue;
                            }

                            mapRefreshRequired = false;
                        }

                        foreach (var slot in plan.Slots
                                     .Where(slot => slot.Enabled && slot.Index < plan.SlotLimit)
                                     .OrderBy(slot => slot.Index))
                        {
                            if (_farmWorkerStop)
                                break;
                            try
                            {
                                if (ReconcileFarmSlot(slot))
                                    continue;
                                // A recalled slot is paused: its march was brought
                                // home and the panel keeps it there until Resume.
                                // It is still reconciled above, so its return is
                                // detected and the slot's state stays truthful.
                                bool recalled;
                                lock (_farmLock)
                                    recalled = _farmRecalledSlots.Contains(slot.Index);
                                if (recalled)
                                    continue;
                                DispatchFarmSlot(game, slot);
                            }
                            catch (Exception exception) when (exception is IOException
                                                              or ObjectDisposedException
                                                              or SocketException
                                                              or InvalidOperationException
                                                              or ArgumentException)
                            {
                                // One slot's failure must not starve the others:
                                // report it and keep walking the plan.
                                if (ShouldReportFarmIssue(slot.Index))
                                    EmitAutoFarmStatus("error", detail: exception.Message);
                            }
                        }

                        MaybeAutoDisconnectNextFarm(plan);
                    }
                    catch (Exception exception) when (exception is IOException or ObjectDisposedException
                                                       or SocketException or InvalidOperationException
                                                       or ArgumentException)
                    {
                        if (ShouldReportFarmIssue(-1))
                            EmitAutoFarmStatus("error", detail: exception.Message);
                    }
                    catch (Exception exception)
                    {
                        if (ShouldReportFarmIssue(-1))
                            EmitAutoFarmStatus("error", detail: exception.Message);
                    }
                }

                _farmWake.WaitOne(TimeSpan.FromSeconds(15));
            }
        }

        // ---- Auto Disconnect For Next Farm ----------------------------------
        //
        // Once every enabled slot's march is gathering (or already walking
        // home) and its home ETA is known, the account disconnects and a
        // delayed phase reconnects shortly before the earliest march is due
        // home. The disconnect/reconnect themselves run on the command
        // thread through internal commands; the wait in between runs off
        // thread so a manual disconnect/connect always wins instantly.
        private static readonly TimeSpan AutoDisconnectMinIdle = TimeSpan.FromSeconds(45);
        private static readonly TimeSpan AutoReconnectLeadTime = TimeSpan.FromSeconds(30);
        private const int AutoReconnectMaxFailures = 5;

        /// <summary>Fold one measured outbound trip into the learned march speed. Caller must hold _farmLock.</summary>
        private void LearnFarmMarchSpeedLocked(FarmTargetMachine machine, WorldEntity node)
        {
            if (machine.ActivatedAtUtc is not { } activated || !node.HasPosition || !_farmHasCastlePosition)
                return;
            var travel = (activated - machine.SentAtUtc).TotalSeconds;
            if (travel < 1)
                return;
            var distance = Math.Max(Math.Abs(node.X - _farmCastleX), Math.Abs(node.Y - _farmCastleY));
            if (distance <= 0)
                return;
            var speed = distance / travel;
            _farmMarchSpeed = _farmMarchSpeed > 0 ? _farmMarchSpeed * 0.5 + speed * 0.5 : speed;
        }

        /// <summary>
        /// The trip one march needs between the castle and its node: measured
        /// outbound time when known, otherwise distance over the learned
        /// march speed (adopted marches, whose outbound trip was never seen).
        /// </summary>
        private TimeSpan? EstimateFarmTravel(FarmTargetMachine machine, WorldEntity? node)
        {
            if (machine.ActivatedAtUtc is { } activated && activated >= machine.SentAtUtc)
                return activated - machine.SentAtUtc;

            lock (_farmLock)
            {
                if (node is { HasPosition: true } && _farmHasCastlePosition && _farmMarchSpeed > 0)
                {
                    var distance = Math.Max(Math.Abs(node.X - _farmCastleX), Math.Abs(node.Y - _farmCastleY));
                    if (distance > 0)
                        return TimeSpan.FromSeconds(distance / _farmMarchSpeed);
                }
            }

            return null;
        }

        private static ulong FarmMarchLoad(AutoFarmSlotPayload slot) =>
            FarmCatalog.LoadOf(slot.TroopId) * slot.TroopCount +
            (slot.VehicleId != 0 && slot.VehicleId != slot.TroopId ? FarmCatalog.LoadOf(slot.VehicleId) : 0UL);

        private static double? FarmCatalogRatePerSecond(WorldEntity? node)
        {
            if (node?.ResourceConfigId is not { } configId || FarmCatalog.NodeByConfigId(configId) is not { Hourly: > 0 } definition)
                return null;
            return definition.Hourly / 3600.0;
        }

        /// <summary>Fallback march speed (Chebyshev units/s) before any trip is measured; real trips run ~1250–1350, so 1000 errs on the safe (longer) side. Guarded-read under _farmLock by callers.</summary>
        private const double FarmDefaultMarchSpeed = 1000.0;

        /// <summary>Seconds for a march between the castle and (<paramref name="x"/>, <paramref name="y"/>): learned speed when known, else the safe default. Caller holds _farmLock.</summary>
        private double EstimateTravelSecondsLocked(long x, long y)
        {
            if (!_farmHasCastlePosition)
                return 0;
            var distance = Math.Max(Math.Abs(x - _farmCastleX), Math.Abs(y - _farmCastleY));
            if (distance <= 0)
                return 0;
            var speed = _farmMarchSpeed > 0 ? _farmMarchSpeed : FarmDefaultMarchSpeed;
            return distance / speed;
        }

        /// <summary>
        /// The outbound trip of one target machine for the walk-home hold:
        /// the measured trip when the march was seen arriving, otherwise the
        /// castle↔node distance over the learned speed (adopted marches were
        /// never measured — a zero there collapses the hold to the 15 s
        /// floor while the real walk home takes ~40 s). Caller holds _farmLock.
        /// </summary>
        private TimeSpan? EstimateFarmTravelLocked(FarmTargetMachine machine)
        {
            if (machine.ActivatedAtUtc is { } activated && activated >= machine.SentAtUtc)
                return activated - machine.SentAtUtc;
            if (!machine.Target.HasPosition)
                return null;
            var seconds = EstimateTravelSecondsLocked(machine.Target.X, machine.Target.Y);
            return seconds > 0 ? TimeSpan.FromSeconds(seconds) : null;
        }

        /// <summary>
        /// How long gathering this march's load takes at the catalog rate (no
        /// hero/tech bonus — an overestimate, the safe direction for a busy
        /// bound). Falls back to 30 minutes when the node rate is unknown.
        /// </summary>
        private static double EstimateFarmGatherSeconds(AutoFarmSlotPayload slot, WorldEntity target)
        {
            var load = FarmMarchLoad(slot);
            var rate = FarmCatalogRatePerSecond(target);
            return rate is { } perSecond && perSecond > 0 && load > 0
                ? load / perSecond
                : TimeSpan.FromMinutes(30).TotalSeconds;
        }

        /// <summary>
        /// Fallback bound for the march-busy gate: from <paramref name="from"/>
        /// (dispatch or arrival), gather + travel home + 5 min margin. The
        /// home evidence (stop/collect) releases the slot long before this
        /// in the normal case. Caller holds _farmLock.
        /// </summary>
        private DateTime EstimateMarchBusyUntilLocked(DateTime from, double gatherSeconds, long x, long y) =>
            from.AddSeconds(gatherSeconds + EstimateTravelSecondsLocked(x, y) + TimeSpan.FromMinutes(5).TotalSeconds);

        /// <summary>
        /// Decision point, called by the farm worker after each slot pass.
        /// When every enabled slot has a march in the farm (Active or
        /// Returning) with a known home ETA comfortably in the future, queue
        /// the internal disconnect command for the command thread.
        /// </summary>
        private void MaybeAutoDisconnectNextFarm(AutoFarmPlanPayload plan)
        {
            if (!plan.AutoDisconnectNextFarm || _game is null || _shutdown)
                return;

            var now = DateTime.UtcNow;
            List<(FarmTargetMachine Machine, WorldEntity? Node)> entries = [];
            string? waitReason = null;
            lock (_farmLock)
            {
                if (_farmAutoCyclePending)
                    return;
                // Never disconnect on top of an unknown dispatch outcome:
                // the evidence that would resolve it (node sighting, home
                // stop, march-time notice) only arrives while connected,
                // and disconnecting would strand the slot in quarantine
                // until the adoption path guesses on the next session.
                if (plan.Slots.Where(slot => slot.Enabled && slot.Index < plan.SlotLimit)
                        .Any(slot => IsFarmOutcomeUnknownLocked(slot.Index)))
                {
                    LogAutoDisconnectDecision("waiting: a slot's march outcome is unknown.");
                    return;
                }
                foreach (var slot in plan.Slots.Where(slot => slot.Enabled && slot.Index < plan.SlotLimit))
                {
                    if (!_farmTargets.TryGet(slot.Index, out var machine) || machine is null)
                    {
                        // No live march: accounted for only while the slot is
                        // pacing a retry (rejection backoff / walk-home hold)
                        // or the human-simulator pause — its army is out or on
                        // the way back, not idle. A slot still searching for a
                        // node keeps the account online.
                        var coolingDown = _farmTargets.RetryAtUtc(slot.Index) is { } retryAt && retryAt > now;
                        var humanWaiting = _farmHumanSimDispatchAt.TryGetValue(slot.Index, out var humanAt) && humanAt > now;
                        if (!coolingDown && !humanWaiting)
                        {
                            waitReason = $"slot {slot.Index + 1} has no march out";
                            break;
                        }
                        continue;
                    }
                    if (machine.Phase == FarmTargetPhase.PendingConfirm)
                    {
                        waitReason = $"slot {slot.Index + 1} is still marching to its node";
                        break;
                    }
                    var node = _farmNodes.TryGet(machine.EntityId, out var live) ? live : null;
                    entries.Add((machine, node));
                }
            }

            if (waitReason is not null)
            {
                LogAutoDisconnectDecision($"waiting: {waitReason}.");
                return;
            }

            if (entries.Count == 0)
            {
                LogAutoDisconnectDecision(
                    "waiting: every accounted slot is between marches; no gathering march to time the wake from.");
                return;
            }

            var homeEtas = new List<DateTime>();
            foreach (var (machine, node) in entries)
            {
                var homeEta = machine.EstimateHomeUtc(
                    now,
                    EstimateFarmTravel(machine, node),
                    FarmCatalogRatePerSecond(node),
                    FarmMarchLoad(machine.Slot));
                if (homeEta is null)
                {
                    // One slot without a usable ETA (e.g. an adopted march
                    // whose travel was never measured) must not freeze the
                    // feature for every other slot: the wake time comes from
                    // the earliest computable march, and this slot is simply
                    // reconciled again after reconnect.
                    LogAutoDisconnectDecision(
                        $"slot {machine.Slot.Index + 1} has no home ETA yet " +
                        $"(phase={machine.Phase}, remaining={machine.LastRemainingResource?.ToString() ?? "unknown"}, " +
                        $"rate={(machine.GatherRatePerSecond is { } learned ? learned.ToString("0.###") : "unlearned")}, " +
                        $"travel={(EstimateFarmTravel(machine, node) is { } travel ? travel.TotalSeconds.ToString("0") + "s" : "unknown")}); " +
                        "waking from the other marches.");
                    continue;
                }
                homeEtas.Add(homeEta.Value);
            }

            if (homeEtas.Count == 0)
            {
                LogAutoDisconnectDecision("waiting: no slot has a computable home ETA yet.");
                return;
            }

            var earliest = homeEtas.Min();
            if (earliest - now < AutoDisconnectMinIdle)
            {
                LogAutoDisconnectDecision(
                    $"earliest home in {(earliest - now).TotalSeconds:0}s is below the {AutoDisconnectMinIdle.TotalSeconds:0}s idle threshold.");
                return;
            }

            var wakeAt = earliest - AutoReconnectLeadTime;
            if (wakeAt < now + TimeSpan.FromSeconds(15))
                return;

            int generation;
            lock (_farmLock)
            {
                if (_farmAutoCyclePending)
                    return;
                generation = ++_farmAutoCycleGeneration;
                _farmAutoCyclePending = true;
                _farmAutoReconnectFailures = 0;
                _farmAutoReconnectAtUtc = wakeAt;
            }

            Enqueue(new BackendCommand
            {
                Action = "farm_auto_disconnect",
                Account = Id,
                AutoCycleGeneration = generation
            });
        }

        /// <summary>Monotonic clock of the last auto-disconnect decision debug line (farm worker thread only).</summary>
        private double _farmAutoDisconnectLastDebugAt;

        /// <summary>Throttled debug line explaining why Auto Disconnect is still waiting.</summary>
        private void LogAutoDisconnectDecision(string reason)
        {
            var now = Monotonic.Now;
            if (now - _farmAutoDisconnectLastDebugAt < 30)
                return;
            _farmAutoDisconnectLastDebugAt = now;
            Log($"Auto Disconnect check: {reason}", "debug");
        }

        /// <summary>Cancel a pending auto cycle (manual disconnect/connect, plan turned off, removal).</summary>
        private void CancelFarmAutoCycle()
        {
            lock (_farmLock)
            {
                _farmAutoCyclePending = false;
                _farmAutoReconnectAtUtc = null;
                _farmAutoReconnectFailures = 0;
                _farmAutoCycleGeneration++;
            }

            _farmAutoCycleWake.Set();
        }

        private void HandleFarmAutoDisconnect(int generation)
        {
            DateTime wakeAt;
            lock (_farmLock)
            {
                if (!_farmAutoCyclePending || generation != _farmAutoCycleGeneration)
                    return;
                if (_farmPlan is not { Enabled: true, AutoDisconnectNextFarm: true } ||
                    _farmAutoReconnectAtUtc is null)
                {
                    _farmAutoCyclePending = false;
                    return;
                }
                wakeAt = _farmAutoReconnectAtUtc.Value;
            }

            var detail =
                $"All marches are gathering; disconnecting until {wakeAt.ToLocalTime():HH:mm:ss} " +
                "so the earliest return can be farmed on time.";
            Log($"Auto Disconnect For Next Farm: {detail}");
            EmitAutoFarmStatus("auto_disconnect", detail: detail);
            Disconnect("Auto Disconnect For Next Farm.");
            StartFarmAutoReconnectDelay(generation);
        }

        private void StartFarmAutoReconnectDelay(int generation)
        {
            _ = Task.Run(() =>
            {
                while (!_shutdown)
                {
                    TimeSpan delay;
                    lock (_farmLock)
                    {
                        if (!_farmAutoCyclePending || generation != _farmAutoCycleGeneration)
                            return;
                        if (_farmAutoReconnectAtUtc is not { } wakeAt)
                            return;
                        delay = wakeAt - DateTime.UtcNow;
                        if (delay > TimeSpan.Zero)
                        {
                            // Reset under the same lock the cancellation path
                            // takes before it Sets the wake, so a stale Set
                            // from an earlier cycle cannot make this Wait
                            // return instantly and busy-spin the delay task.
                            _farmAutoCycleWake.Reset();
                        }
                    }

                    if (delay > TimeSpan.Zero)
                    {
                        // Interruptible wait: Wake signals cancellation.
                        _farmAutoCycleWake.Wait(delay);
                        continue;
                    }

                    Enqueue(new BackendCommand
                    {
                        Action = "farm_auto_reconnect",
                        Account = Id,
                        AutoCycleGeneration = generation
                    });
                    return;
                }
            });
        }

        private void HandleFarmAutoReconnect(int generation)
        {
            lock (_farmLock)
            {
                if (!_farmAutoCyclePending || generation != _farmAutoCycleGeneration || _shutdown)
                    return;
            }

            if (_game is not null)
            {
                CompleteFarmAutoReconnect(generation, "already connected");
                return;
            }

            string? capturePath;
            string? customHost;
            lock (_farmLock)
            {
                capturePath = _lastCapturePath;
                customHost = _lastCustomServerHost;
            }

            try
            {
                Connect(capturePath ?? Id, customHost);
            }
            catch (Exception exception)
            {
                int failures;
                lock (_farmLock)
                {
                    if (generation != _farmAutoCycleGeneration)
                        return;
                    failures = ++_farmAutoReconnectFailures;
                    if (failures < AutoReconnectMaxFailures)
                        _farmAutoReconnectAtUtc = DateTime.UtcNow.AddSeconds(60);
                    else
                    {
                        _farmAutoCyclePending = false;
                        _farmAutoReconnectAtUtc = null;
                    }
                }

                Log($"Auto Disconnect For Next Farm: reconnect attempt {failures} failed ({exception.Message}).", "warn");
                if (failures >= AutoReconnectMaxFailures)
                {
                    EmitAutoFarmStatus("blocked",
                        detail: "Auto reconnect failed several times; reconnect the account manually to resume Auto Farm.");
                    return;
                }

                StartFarmAutoReconnectDelay(generation);
                return;
            }

            CompleteFarmAutoReconnect(generation, "reconnected");
        }

        private void CompleteFarmAutoReconnect(int generation, string how)
        {
            lock (_farmLock)
            {
                if (!_farmAutoCyclePending || generation != _farmAutoCycleGeneration)
                    return;
                _farmAutoCyclePending = false;
                _farmAutoReconnectAtUtc = null;
                _farmAutoReconnectFailures = 0;
            }

            if (_farmPlan is { Enabled: true })
            {
                EnsureFarmWorker();
                _farmWake.Set();
            }

            Log($"Auto Disconnect For Next Farm: {how}; Auto Farm resumed.");
            EmitAutoFarmStatus("auto_reconnect",
                detail: "Back online for the next farm cycle; Auto Farm resumed.");
        }

        // ---- reward collection (fleet scheduler entry point) ----------------

        /// <summary>
        /// Queue one full reward-collection cycle on this account's command
        /// thread and wait for it to finish. Called by the fleet scheduler,
        /// which walks the accounts one by one — never in a burst.
        /// </summary>
        /// <summary>Ask an in-flight gift-collect pass to stop between steps.</summary>
        internal void CancelGiftCollectPass() => _giftCollectCancelRequested = true;

        internal GiftCollectOutcome? EnqueueGiftCollect(int generation)
        {
            var completion = new TaskCompletionSource<GiftCollectOutcome>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            _giftCollectCancelRequested = false;
            lock (_giftStateLock)
            {
                if (_giftCollectTcs is not null)
                {
                    // A previous pass is still running on the command thread
                    // (its fleet wait already timed out). Overwriting its TCS
                    // would orphan it and hand its result to this pass, so
                    // report failure instead of queueing a duplicate pass.
                    return null;
                }

                _giftCollectTcs = completion;
                if (_shutdown)
                {
                    // The command thread is gone and will never complete this
                    // collect; fail fast instead of parking the fleet thread
                    // in the 300 s wait below. (A shutdown racing in after
                    // this check still completes the pending TCS via
                    // Disconnect's lock block.)
                    _giftCollectTcs = null;
                    return null;
                }
            }
            Enqueue(new BackendCommand
            {
                Action = "gift_collect",
                Account = Id,
                GiftCollectGeneration = generation
            });
            if (!completion.Task.Wait(TimeSpan.FromSeconds(300)))
            {
                lock (_giftStateLock)
                {
                    if (ReferenceEquals(_giftCollectTcs, completion))
                        _giftCollectTcs = null;
                }

                return null;
            }

            return completion.Task.Result;
        }

        private void HandleGiftCollect(int generation)
        {
            var outcome = new GiftCollectOutcome();
            var game = _game;
            if (game is null)
            {
                outcome.Error = "not connected";
                CompleteGiftCollect(outcome);
                return;
            }

            try
            {
                CollectAllianceGifts(game, outcome);
                if (!_shutdown && _game is not null && !_giftCollectCancelRequested)
                    CollectAllianceFortRewards(game, outcome);
                if (!_shutdown && _game is not null && !_giftCollectCancelRequested)
                    CollectActivityRewards(game, outcome);
                if (!_shutdown && _game is not null && !_giftCollectCancelRequested)
                    CollectMallRewards(game, outcome);
            }
            catch (Exception exception) when (exception is IOException or SocketException
                                              or ObjectDisposedException or InvalidOperationException)
            {
                outcome.Error = exception.Message;
            }

            CompleteGiftCollect(outcome);
        }

        private void CompleteGiftCollect(GiftCollectOutcome outcome)
        {
            TaskCompletionSource<GiftCollectOutcome>? pending;
            lock (_giftStateLock)
            {
                pending = _giftCollectTcs;
                _giftCollectTcs = null;
            }
            pending?.TrySetResult(outcome);

            var fortResources = new JsonArray();
            foreach (var group in outcome.AllianceFortResources
                         .GroupBy(resource => (resource.ResType, resource.SubType))
                         .OrderBy(group => group.Key.ResType)
                         .ThenBy(group => group.Key.SubType))
            {
                var amount = group.Aggregate(0UL, (sum, resource) =>
                    sum > ulong.MaxValue - resource.Value ? ulong.MaxValue : sum + resource.Value);
                fortResources.Add(new JsonObject
                {
                    ["res_type"] = group.Key.ResType,
                    ["sub_type"] = group.Key.SubType,
                    ["amount"] = amount
                });
            }

            _emit("gift_collect_result", Id, new JsonObject
            {
                ["success"] = outcome.Error is null,
                ["error"] = outcome.Error,
                ["gifts_claimed"] = outcome.GiftsClaimed,
                ["activities_claimed"] = outcome.ActivitiesClaimed,
                ["mall_claimed"] = outcome.MallClaimed,
                ["alliance_fort_claims"] = outcome.AllianceFortClaims,
                ["alliance_fort_resources"] = fortResources,
                ["errors"] = outcome.Errors
            });

            var total = outcome.GiftsClaimed + outcome.ActivitiesClaimed + outcome.MallClaimed +
                        outcome.AllianceFortClaims;
            if (total > 0 || outcome.Errors > 0 || outcome.Error is not null)
            {
                Log($"Reward collect: {outcome.GiftsClaimed} alliance gifts, " +
                    $"{outcome.ActivitiesClaimed} activity rewards, {outcome.MallClaimed} shop rewards, " +
                    $"{outcome.AllianceFortClaims} Alliance Fort claims" +
                    (outcome.Errors > 0 ? $" ({outcome.Errors} failed)" : "") + ".");
            }
        }

        /// <summary>Send one request and wait for its reply (15 s). Null = timeout or broken connection.</summary>
        private GiftStepReply? AwaitGiftStep(Func<byte[]> buildRequest, Func<GiftStepReply, bool>? matches = null)
        {
            var game = _game;
            if (game is null)
                return null;
            var completion = new TaskCompletionSource<GiftStepReply>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_giftStepLock)
            {
                _giftStepPending = completion;
                _giftStepMatches = matches;
            }
            try
            {
                game.Send(buildRequest());
            }
            catch (Exception exception) when (exception is IOException or SocketException or ObjectDisposedException)
            {
                ClearGiftStepPending(completion);
                return null;
            }

            if (!completion.Task.Wait(TimeSpan.FromSeconds(15)))
            {
                ClearGiftStepPending(completion);
                return null;
            }

            return completion.Task.Result;
        }

        private void ClearGiftStepPending(TaskCompletionSource<GiftStepReply> completion)
        {
            lock (_giftStepLock)
            {
                if (ReferenceEquals(_giftStepPending, completion))
                {
                    _giftStepPending = null;
                    _giftStepMatches = null;
                }
            }
        }

        private void CompleteGiftStep(GiftStepReply reply, bool force = false)
        {
            TaskCompletionSource<GiftStepReply>? pending;
            lock (_giftStepLock)
            {
                if (_giftStepPending is null)
                    return;
                // A late reply to a timed-out step must not complete the next
                // step's await: every caller supplies an identity predicate
                // (kind + type/activity), and a mismatch drops the stale reply.
                if (!force && _giftStepMatches is not null && !_giftStepMatches(reply))
                    return;
                pending = _giftStepPending;
                _giftStepPending = null;
                _giftStepMatches = null;
            }
            pending?.TrySetResult(reply);
        }

        private AllianceFortClaimResult? AwaitAllianceFortClaim(GameClient game)
        {
            var completion = new TaskCompletionSource<AllianceFortClaimResult>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_allianceFortClaimLock)
            {
                if (_allianceFortClaimPending is not null)
                    return null;
                _allianceFortClaimPending = completion;
            }

            try
            {
                game.Send(Protocol.BuildAllianceFortClaimRequest());
            }
            catch (Exception exception) when (exception is IOException or SocketException
                                               or ObjectDisposedException or InvalidOperationException)
            {
                lock (_allianceFortClaimLock)
                {
                    if (ReferenceEquals(_allianceFortClaimPending, completion))
                        _allianceFortClaimPending = null;
                }
                Log($"Could not claim Alliance Fort resources: {exception.Message}", "warn");
                return null;
            }

            if (!completion.Task.Wait(TimeSpan.FromSeconds(15)))
            {
                lock (_allianceFortClaimLock)
                {
                    if (ReferenceEquals(_allianceFortClaimPending, completion))
                        _allianceFortClaimPending = null;
                }
                return null;
            }

            return completion.Task.Result;
        }

        private void CompleteAllianceFortClaim(AllianceFortClaimResult reply)
        {
            TaskCompletionSource<AllianceFortClaimResult>? pending;
            lock (_allianceFortClaimLock)
            {
                pending = _allianceFortClaimPending;
                _allianceFortClaimPending = null;
            }
            pending?.TrySetResult(reply);
        }

        private void CollectAllianceFortRewards(GameClient game, GiftCollectOutcome outcome)
        {
            var reply = AwaitAllianceFortClaim(game);
            if (reply is null || reply.ErrorCode != 0)
            {
                outcome.Errors++;
                if (reply is { ErrorCode: not 0 })
                    Log($"Alliance Fort resource claim was rejected (error {reply.ErrorCode}).", "warn");
                return;
            }

            var rewards = reply.Resources.Where(resource => resource.Value > 0).ToArray();
            if (rewards.Length == 0)
                return;

            _stats.NoteAllianceFortClaim(rewards, DateTime.UtcNow);
            outcome.AllianceFortClaims++;
            outcome.AllianceFortResources.AddRange(rewards);
            EmitAccountStats();
            EmitAllianceTechStatus();
        }

        private void CollectAllianceGifts(GameClient game, GiftCollectOutcome outcome)
        {
            foreach (var type in new[] { GuildGiftTypes.Normal, GuildGiftTypes.Rare })
            {
                if (_shutdown || _game is null || _giftCollectCancelRequested)
                    return;
                var reply = AwaitGiftStep(() => Protocol.BuildGuildGiftClaimAllRequest(type),
                    reply => reply.Kind == GiftStepKind.GiftClaimAll && reply.Type == type);
                if (reply is { ErrorCode: 0 })
                {
                    outcome.GiftsClaimed += reply.ClaimedCount;
                    continue;
                }

                // Claim-all refused or timed out (the shopping-rewards
                // Collect All is a Privileges Subscription perk): claim this
                // type's gifts one by one, which needs no subscription.
                CollectAllianceGiftsOneByOne(game, outcome, type);
            }

            CollectAllianceGiftsOneByOne(game, outcome, GuildGiftTypes.Guild);
        }

        private void CollectAllianceGiftsOneByOne(GameClient game, GiftCollectOutcome outcome, uint type)
        {
            var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            List<GuildGiftEntry> pending;
            lock (_giftStateLock)
            {
                pending = _guildGifts.Values
                    .Where(gift => gift.Type == type && !gift.Entry.IsClaimed &&
                                   (gift.Entry.ExpiredTime == 0 || gift.Entry.ExpiredTime > nowUnix))
                    .Select(gift => gift.Entry)
                    .ToList();
            }

            foreach (var entry in pending)
            {
                if (_shutdown || _game is null || _giftCollectCancelRequested)
                    return;
                var reply = AwaitGiftStep(() => Protocol.BuildGuildGiftClaimRequest(type, entry.UniqueId),
                    reply => reply.Kind == GiftStepKind.GiftClaim && reply.Type == type);
                if (reply is { ErrorCode: 0 })
                {
                    outcome.GiftsClaimed++;
                    lock (_giftStateLock)
                        _guildGifts.Remove(entry.UniqueId);
                }
                else
                {
                    outcome.Errors++;
                }
            }
        }

        private void CollectActivityRewards(GameClient game, GiftCollectOutcome outcome)
        {
            List<(uint ActivityId, uint SubId, List<uint> TaskIds)> groups;
            lock (_giftStateLock)
            {
                groups = _activityTasks
                    .Select(pair => (
                        pair.Key.ActivityId,
                        pair.Key.SubId,
                        pair.Value
                            .Where(task => task.Value == 2)
                            .Select(task => task.Key)
                            .ToList()))
                    .Where(group => group.Item3.Count > 0)
                    .ToList();
            }

            foreach (var (activityId, subId, taskIds) in groups)
            {
                if (_shutdown || _game is null || _giftCollectCancelRequested)
                    return;
                var reply = AwaitGiftStep(
                    () => Protocol.BuildActivityAllTaskRewardRequest(activityId, subId, taskIds),
                    reply => reply.Kind == GiftStepKind.ActivityAll &&
                             reply.ActivityId == activityId && reply.SubId == subId);
                if (reply is { ErrorCode: 0 })
                {
                    outcome.ActivitiesClaimed += reply.ClaimedCount > 0 ? reply.ClaimedCount : taskIds.Count;
                    lock (_giftStateLock)
                    {
                        if (_activityTasks.TryGetValue((activityId, subId), out var tasks))
                        {
                            foreach (var taskId in taskIds)
                                tasks[taskId] = 3;
                        }
                    }
                }
                else
                {
                    outcome.Errors++;
                }
            }
        }

        private void CollectMallRewards(GameClient game, GiftCollectOutcome outcome)
        {
            List<uint> activityIds;
            lock (_giftStateLock)
                activityIds = _mallActivities.Keys.ToList();

            foreach (var activityId in activityIds)
            {
                if (_shutdown || _game is null || _giftCollectCancelRequested)
                    return;
                var reply = AwaitGiftStep(() => Protocol.BuildNewMallFetchAllTaskRewardRequest(activityId),
                    reply => reply.Kind == GiftStepKind.MallFetch && reply.ActivityId == activityId);
                if (reply is { ErrorCode: 0 })
                {
                    outcome.MallClaimed++;
                    continue;
                }

                // Fetch-all refused: claim this activity's finished tasks one by one.
                List<uint> claimable;
                lock (_giftStateLock)
                {
                    claimable = _mallActivities.TryGetValue(activityId, out var tasks)
                        ? tasks.Where(task => task.Status == Protocol.TaskStatusAward).Select(task => task.TaskId).ToList()
                        : [];
                }

                foreach (var taskId in claimable)
                {
                    if (_shutdown || _game is null || _giftCollectCancelRequested)
                        return;
                    var single = AwaitGiftStep(
                        () => Protocol.BuildNewMallFetchTaskRewardRequest(activityId, taskId),
                        reply => reply.Kind == GiftStepKind.MallFetch && reply.ActivityId == activityId);
                    if (single is { ErrorCode: 0 })
                        outcome.MallClaimed++;
                    else
                        outcome.Errors++;
                }
            }
        }

        /// <summary>
        /// Queue one full donation cycle on this account's command thread and
        /// wait for it to finish. Called by the fleet scheduler, which walks
        /// the accounts one by one — never in a burst.
        /// </summary>
        /// <summary>Ask an in-flight donation pass to stop between donations.</summary>
        internal void CancelAllianceTechPass() => _allianceTechCancelRequested = true;

        internal AllianceTechOutcome? EnqueueAllianceTechDonate(int generation)
        {
            var completion = new TaskCompletionSource<AllianceTechOutcome>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            _allianceTechCancelRequested = false;
            lock (_guildTechLock)
            {
                if (_allianceTechTcs is not null)
                {
                    // Previous pass still running: never overwrite its TCS
                    // (see EnqueueGiftCollect).
                    return null;
                }

                _allianceTechTcs = completion;
                if (_shutdown)
                {
                    _allianceTechTcs = null;
                    return null;
                }
            }
            Enqueue(new BackendCommand
            {
                Action = "alliance_tech_donate",
                Account = Id,
                AllianceTechGeneration = generation
            });
            if (!completion.Task.Wait(TimeSpan.FromSeconds(300)))
            {
                lock (_guildTechLock)
                {
                    if (ReferenceEquals(_allianceTechTcs, completion))
                        _allianceTechTcs = null;
                }

                return null;
            }

            return completion.Task.Result;
        }

        private void HandleAllianceTechDonate(int generation, uint? maxDonations = null)
        {
            _ = generation; // informational only; the sequence re-reads live state
            var outcome = new AllianceTechOutcome();
            _stats.BeginAllianceTechPass();
            var game = _game;
            if (game is null)
            {
                outcome.Error = "not connected";
                CompleteAllianceTechDonate(outcome);
                return;
            }

            try
            {
                DonateAllianceTechnology(game, outcome, maxDonations);
            }
            catch (Exception exception) when (exception is IOException or SocketException
                                              or ObjectDisposedException or InvalidOperationException)
            {
                outcome.Error = exception.Message;
            }

            CompleteAllianceTechDonate(outcome);
        }

        private void CompleteAllianceTechDonate(AllianceTechOutcome outcome)
        {
            TaskCompletionSource<AllianceTechOutcome>? pending;
            lock (_guildTechLock)
            {
                pending = _allianceTechTcs;
                _allianceTechTcs = null;
            }
            pending?.TrySetResult(outcome);

            _emit("alliance_tech_result", Id, new JsonObject
            {
                ["success"] = outcome.Error is null,
                ["error"] = outcome.Error,
                ["note"] = outcome.Note,
                ["donated"] = outcome.Donated,
                ["errors"] = outcome.Errors,
                ["chances_left"] = outcome.ChancesLeft,
                ["tech_id"] = outcome.LastTechId,
                ["is_skill"] = outcome.LastIsSkill,
                ["donations"] = BuildAllianceTechDonationsJson(
                    _stats.Snapshot(DateTime.UtcNow).AllianceTechDonations)
            });

            if (outcome.Donated > 0 || outcome.Errors > 0)
            {
                var donations = _stats.Snapshot(DateTime.UtcNow).AllianceTechDonations;
                var donationSummary = string.Join(", ", donations.Select(donation =>
                    $"{donation.TechName} × {donation.Count}"));
                Log($"Alliance Technology: donated {outcome.Donated} time(s)" +
                    (donationSummary.Length > 0 ? $" ({donationSummary})" : "") +
                    (outcome.ChancesLeft > 0 ? $"; {outcome.ChancesLeft} chance(s) left" : "") +
                    (outcome.Errors > 0 ? $" ({outcome.Errors} failed)" : "") + ".");
            }

            EmitAccountStats();
        }

        /// <summary>Send one request and wait for its reply (15 s). Null = timeout or broken connection.</summary>
        private AllianceTechStepReply? AwaitAllianceTechStep(
            Func<byte[]> buildRequest, Func<AllianceTechStepReply, bool>? matches = null)
        {
            var game = _game;
            if (game is null)
                return null;
            var completion = new TaskCompletionSource<AllianceTechStepReply>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_techStepLock)
            {
                _techStepPending = completion;
                _techStepMatches = matches;
            }
            try
            {
                game.Send(buildRequest());
            }
            catch (Exception exception) when (exception is IOException or SocketException or ObjectDisposedException)
            {
                ClearAllianceTechStepPending(completion);
                return null;
            }

            if (!completion.Task.Wait(TimeSpan.FromSeconds(15)))
            {
                ClearAllianceTechStepPending(completion);
                return null;
            }

            return completion.Task.Result;
        }

        private void ClearAllianceTechStepPending(TaskCompletionSource<AllianceTechStepReply> completion)
        {
            lock (_techStepLock)
            {
                if (ReferenceEquals(_techStepPending, completion))
                {
                    _techStepPending = null;
                    _techStepMatches = null;
                }
            }
        }

        private void CompleteAllianceTechStep(AllianceTechStepReply reply, bool force = false)
        {
            TaskCompletionSource<AllianceTechStepReply>? pending;
            lock (_techStepLock)
            {
                if (_techStepPending is null)
                    return;
                // Same stale-reply guard as CompleteGiftStep: a late reply to
                // a timed-out step must not complete the next step's await.
                if (!force && _techStepMatches is not null && !_techStepMatches(reply))
                    return;
                pending = _techStepPending;
                _techStepPending = null;
                _techStepMatches = null;
            }
            pending?.TrySetResult(reply);
        }

        /// <summary>
        /// Wait (briefly) for the login-burst pushes that carry the alliance
        /// technology state and the account's donation chances. False when
        /// they never arrived (no alliance, or the session ended).
        /// </summary>
        private bool WaitForGuildTechState()
        {
            var deadline = Monotonic.Now + 20;
            while (Monotonic.Now < deadline)
            {
                lock (_guildTechLock)
                {
                    if (_guildTechSnapshotReceived && _guildTechDonateInfo is not null)
                        return true;
                }

                if (_shutdown || _game is null || _allianceTechCancelRequested)
                    return false;
                Thread.Sleep(250);
            }

            lock (_guildTechLock)
                return _guildTechSnapshotReceived && _guildTechDonateInfo is not null;
        }

        private GuildTechSnapshot? SnapshotGuildTech()
        {
            lock (_guildTechLock)
            {
                if (!_guildTechSnapshotReceived || _guildTechDonateInfo is null)
                    return null;
                return new GuildTechSnapshot(
                    new Dictionary<uint, GuildTechInfoData>(_guildTechInfos),
                    new Dictionary<uint, GuildTechSkillData>(_guildTechSkills),
                    _guildTechRecommendedId,
                    _guildTechRecommendedIsSkill,
                    _guildTechResearchTechId,
                    _guildTechUsingSkillId,
                    _guildTechSkillEndTime,
                    _guildTechDonateInfo);
            }
        }

        private void EmitAllianceTechStatus(bool refreshMarked = false)
        {
            var snapshot = SnapshotGuildTech();
            var guild = GetGuildState();
            if (refreshMarked && snapshot is not null && snapshot.RecommendedId != 0 &&
                !snapshot.Techs.ContainsKey(snapshot.RecommendedId))
            {
                var recommendedId = snapshot.RecommendedId;
                AwaitAllianceTechStep(
                    () => Protocol.BuildGuildTechInfoRequest(recommendedId),
                    reply => reply.Donate is null &&
                               (reply.Info is null || reply.Info.TechId == recommendedId));
                snapshot = SnapshotGuildTech();
            }

            if (snapshot is null)
            {
                _emit("alliance_tech_status", Id, new JsonObject
                {
                    ["known"] = false,
                    ["guild_known"] = guild.Known,
                    ["guild_id"] = guild.GuildId is null ? null : JsonValue.Create(guild.GuildId.Value),
                    ["guild_name"] = guild.DisplayName,
                    ["techs"] = new JsonArray()
                });
                return;
            }

            var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var chances = AllianceTechCatalog.AvailableChances(snapshot.DonateInfo, nowUnix);
            var rows = new JsonArray();
            foreach (var definition in AllianceTechCatalog.All
                         .OrderBy(tech => tech.Index)
                         .ThenBy(tech => tech.Id))
            {
                var info = snapshot.Techs.GetValueOrDefault(definition.Id);
                var skillInfo = snapshot.Skills.GetValueOrDefault(definition.Id);
                var isSkill = definition.IsSkill;
                var nextLevel = definition.IsRepeatable ? 1u : info is null ? 0u : info.Level + 1;
                var next = nextLevel == 0 ? null : definition.Level(nextLevel);
                var currentProgress = isSkill ? skillInfo?.Energy : info?.Points;
                var requiredProgress = next?.DonationProgress ?? 0;
                var remainingProgress = currentProgress is { } progress
                    ? Math.Max(0, requiredProgress - progress)
                    : 0;
                var donationLevel = DonatableGuildTechLevel(snapshot, definition.Id, isSkill, nowUnix);
                var resourceOwned = next is null ? null : BasicResourceAmount(next.ResourceId);
                int? chancesToFill = next is null || next.ResourceAmount == 0 || currentProgress is null
                    ? null
                    : (int)Math.Min(int.MaxValue,
                        Math.Ceiling(remainingProgress / (double)next.ResourceAmount));
                var affordableChances = chancesToFill;
                if (affordableChances is not null && resourceOwned is { } owned)
                {
                    affordableChances = Math.Min(affordableChances.Value,
                        (int)Math.Min(int.MaxValue, owned / next!.ResourceAmount));
                }

                var blockReason = GuildTechDonationBlockReason(
                    snapshot, definition, info, skillInfo, nowUnix);
                rows.Add(new JsonObject
                {
                    ["id"] = definition.Id,
                    ["name"] = AllianceTechCatalog.NameOf(definition.Id),
                    ["tab"] = definition.Index,
                    ["is_skill"] = isSkill,
                    ["is_marked"] = definition.Id == snapshot.RecommendedId,
                    ["is_recommended_skill"] = definition.Id == snapshot.RecommendedId &&
                                               snapshot.RecommendedIsSkill,
                    ["level"] = info is null ? null : JsonValue.Create(info.Level),
                    ["max_level"] = definition.MaxLv,
                    ["next_level"] = nextLevel == 0 ? null : JsonValue.Create(nextLevel),
                    ["progress"] = currentProgress is null ? null : JsonValue.Create(currentProgress.Value),
                    ["required"] = next is null ? null : JsonValue.Create(requiredProgress),
                    ["remaining"] = currentProgress is null || next is null
                        ? null
                        : JsonValue.Create(remainingProgress),
                    ["resource_id"] = next?.ResourceId,
                    ["resource_per_chance"] = next?.ResourceAmount,
                    ["chances_to_fill"] = chancesToFill,
                    ["affordable_chances_to_fill"] = affordableChances,
                    ["can_donate"] = donationLevel > 0,
                    ["blocked_reason"] = blockReason
                });
            }

            var markedName = AllianceTechCatalog.NameOf(snapshot.RecommendedId);
            _emit("alliance_tech_status", Id, new JsonObject
            {
                ["known"] = true,
                ["marked_id"] = snapshot.RecommendedId,
                ["marked_name"] = snapshot.RecommendedId == 0 ? string.Empty : markedName,
                ["marked_is_skill"] = snapshot.RecommendedIsSkill,
                ["chances_left"] = chances,
                ["guild_known"] = guild.Known,
                ["guild_id"] = guild.GuildId is null ? null : JsonValue.Create(guild.GuildId.Value),
                ["guild_name"] = guild.DisplayName,
                ["techs"] = rows
            });
        }

        private static string GuildTechDonationBlockReason(
            GuildTechSnapshot snapshot,
            AllianceTechDefinition definition,
            GuildTechInfoData? info,
            GuildTechSkillData? skillInfo,
            long nowUnix)
        {
            if (info is null)
                return "missing_level_state";
            if (definition.IsSkill && skillInfo is null)
                return "missing_skill_state";
            if (!definition.IsRepeatable && info.Level >= definition.MaxLv)
                return "max_level";

            var level = definition.IsRepeatable ? definition.Level(1) : definition.NextLevel(info.Level);
            if (level is null)
                return "max_level";
            if (!definition.IsSkill && definition.Id == snapshot.ResearchTechId)
                return "researching";
            if (definition.IsSkill && definition.Id == snapshot.UsingSkillId &&
                snapshot.SkillEndTime > nowUnix)
            {
                return "skill_active";
            }

            var progress = definition.IsSkill ? skillInfo!.Energy : info.Points;
            if (level.DonationProgress > 0 && progress >= level.DonationProgress)
                return "full";
            if (level.Requires.Any(requirement =>
                    (snapshot.Techs.GetValueOrDefault(requirement.TechId)?.Level ?? 0) < requirement.Level))
            {
                return "prerequisites";
            }

            return "ready";
        }

        private static bool ResolveGuildTechIsSkill(
            GuildTechSnapshot snapshot, uint techId, IReadOnlyDictionary<uint, bool> overrides)
        {
            if (overrides.TryGetValue(techId, out var flipped))
                return flipped;
            if (AllianceTechCatalog.Find(techId) is { } definition)
                return definition.IsSkill;
            if (snapshot.Skills.ContainsKey(techId))
                return true;
            return techId == snapshot.RecommendedId && snapshot.RecommendedIsSkill;
        }

        /// <summary>
        /// The next level to name (current + 1, or level 1 for a repeatable
        /// node), or 0 when the technology cannot receive donations right now —
        /// mirroring the game client's own rules: not maxed, not already
        /// full of points, not being researched, prerequisites finished.
        /// Without a catalog entry only the wire state is known, so the
        /// technology is tried and the server's error decides.
        /// </summary>
        private static uint DonatableGuildTechLevel(
            GuildTechSnapshot snapshot, uint techId, bool isSkill, long nowUnix)
        {
            var info = snapshot.Techs.GetValueOrDefault(techId);
            if (info is null)
                return 0;
            if (isSkill)
            {
                if (!snapshot.Skills.ContainsKey(techId))
                    return 0;
            }

            var currentLevel = info.Level;
            var points = info.Points;

            if (AllianceTechCatalog.Find(techId) is { } definition)
            {
                if (!definition.IsRepeatable && currentLevel >= definition.MaxLv)
                    return 0;
                var next = definition.IsRepeatable
                    ? definition.Level(1)
                    : definition.NextLevel(currentLevel);
                if (next is null)
                    return 0;
                if (!isSkill && techId == snapshot.ResearchTechId)
                    return 0;
                if (isSkill)
                {
                    if (techId == snapshot.UsingSkillId && snapshot.SkillEndTime > nowUnix)
                        return 0;
                    var energy = snapshot.Skills.GetValueOrDefault(techId)?.Energy ?? 0;
                    if (next.DonationProgress > 0 && energy >= next.DonationProgress)
                        return 0;
                }
                else if (next.DonationProgress > 0 && points >= next.DonationProgress)
                {
                    return 0;
                }

                foreach (var (requiredTech, requiredLevel) in next.Requires)
                {
                    if ((snapshot.Techs.GetValueOrDefault(requiredTech)?.Level ?? 0) < requiredLevel)
                        return 0;
                }

                return next.Level;
            }

            return info is null ? 0 : info.Level + 1;
        }

        /// <summary>
        /// The next technology to donate to, mirroring the game client's own
        /// quick-donate choice: the alliance-recommended ("marked")
        /// technology first, then the first regular technology that can
        /// still receive donations (panel tabs in order), then a skill,
        /// then the repeatable Sustained Battle node.
        /// Technologies in unavailable already failed this pass.
        /// </summary>
        private static uint PickGuildTechTarget(
            GuildTechSnapshot snapshot,
            long nowUnix,
            IReadOnlySet<uint> unavailable,
            IReadOnlyDictionary<uint, bool> skillOverrides,
            out bool isSkill,
            out uint nextLevel)
        {
            isSkill = false;
            nextLevel = 0;
            var foundSkill = false;
            uint foundLevel = 0;

            bool Try(uint techId)
            {
                if (techId == 0 || unavailable.Contains(techId))
                    return false;
                var skill = ResolveGuildTechIsSkill(snapshot, techId, skillOverrides);
                var level = DonatableGuildTechLevel(snapshot, techId, skill, nowUnix);
                if (level == 0)
                    return false;
                foundSkill = skill;
                foundLevel = level;
                return true;
            }

            if (Try(snapshot.RecommendedId))
            {
                isSkill = foundSkill;
                nextLevel = foundLevel;
                return snapshot.RecommendedId;
            }

            var candidates = snapshot.Techs.Keys
                .Concat(snapshot.Skills.Keys)
                .Concat(AllianceTechCatalog.All.Select(tech => tech.Id))
                .Distinct()
                .OrderBy(id => AllianceTechCatalog.Find(id)?.Index ?? 9)
                .ThenBy(id => id)
                .ToList();
            var finiteCandidates = candidates
                .Where(id => AllianceTechCatalog.Find(id)?.IsRepeatable != true)
                .ToList();

            foreach (var techId in finiteCandidates)
            {
                if (!ResolveGuildTechIsSkill(snapshot, techId, skillOverrides) && Try(techId))
                {
                    isSkill = foundSkill;
                    nextLevel = foundLevel;
                    return techId;
                }
            }

            foreach (var techId in finiteCandidates)
            {
                if (ResolveGuildTechIsSkill(snapshot, techId, skillOverrides) && Try(techId))
                {
                    isSkill = foundSkill;
                    nextLevel = foundLevel;
                    return techId;
                }
            }

            foreach (var techId in candidates.Where(id => AllianceTechCatalog.Find(id)?.IsRepeatable == true))
            {
                if (Try(techId))
                {
                    isSkill = foundSkill;
                    nextLevel = foundLevel;
                    return techId;
                }
            }

            return 0;
        }

        /// <summary>How much of one basic resource (2 oil, 3 food, 4 wood, 5 steel) the account owns; null when unknown yet.</summary>
        private ulong? BasicResourceAmount(uint resourceId)
        {
            lock (_playerLock)
            {
                return _playerBase switch
                {
                    null => null,
                    _ when resourceId == 2 => _playerBase.Oil,
                    _ when resourceId == 3 => _playerBase.Food,
                    _ when resourceId == 4 => _playerBase.Wood,
                    _ when resourceId == 5 => _playerBase.Steel,
                    _ => null
                };
            }
        }

        private void DonateAllianceTechnology(GameClient game, AllianceTechOutcome outcome, uint? maxDonations = null)
        {
            var remainingDonations = maxDonations;
            if (remainingDonations == 0)
            {
                outcome.Note = "donation limit is zero";
                return;
            }

            if (!WaitForGuildTechState())
            {
                // No technology data arrived with the login burst (the
                // account is probably not in an alliance). Nothing to do;
                // the next pass retries with a fresh session's pushes.
                outcome.Note = "alliance technology data not received";
                Log("Alliance Technology: no technology data received for this account; skipping its donation.", "debug");
                return;
            }

            var unavailable = new HashSet<uint>();
            var skillOverrides = new Dictionary<uint, bool>();
            var levelRefreshed = new HashSet<uint>();
            var skillFlipped = new HashSet<uint>();
            var attempts = 0;

            while (!_shutdown && _game is not null && !_allianceTechCancelRequested && attempts < 80 &&
                   (!remainingDonations.HasValue || remainingDonations.Value > 0))
            {
                var snapshot = SnapshotGuildTech();
                if (snapshot is null)
                {
                    outcome.Note = "alliance technology data lost";
                    return;
                }

                var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var chances = AllianceTechCatalog.AvailableChances(snapshot.DonateInfo, nowUnix);
                outcome.ChancesLeft = chances;
                if (chances <= 0)
                    return;

                if (snapshot.RecommendedId != 0 &&
                    !snapshot.Techs.ContainsKey(snapshot.RecommendedId))
                {
                    var markedId = snapshot.RecommendedId;
                    if (!levelRefreshed.Add(markedId))
                    {
                        outcome.Note = $"marked technology {AllianceTechCatalog.NameOf(markedId)} has no level data";
                        return;
                    }

                    Log($"Alliance Technology: requesting current level for marked {AllianceTechCatalog.NameOf(markedId)} (#{markedId}) before selecting a donation target.", "debug");
                    var markedInfoReply = AwaitAllianceTechStep(
                        () => Protocol.BuildGuildTechInfoRequest(markedId),
                        reply => reply.Donate is null &&
                                 (reply.Info is null || reply.Info.TechId == markedId));
                    if (markedInfoReply?.Info?.Info is null)
                    {
                        outcome.Note = $"could not read marked technology {AllianceTechCatalog.NameOf(markedId)}";
                        outcome.Errors++;
                        return;
                    }

                    continue;
                }

                var target = PickGuildTechTarget(snapshot, nowUnix, unavailable, skillOverrides,
                    out var isSkill, out var nextLevel);
                if (target == 0)
                {
                    var marked = snapshot.RecommendedId == 0
                        ? "none"
                        : $"#{snapshot.RecommendedId}{(snapshot.RecommendedIsSkill ? " (skill)" : "")}";
                    outcome.Note =
                        $"no eligible target (marked {marked}; {snapshot.Techs.Count} technology records, {snapshot.Skills.Count} skill records)";
                    Log($"Alliance Technology: {outcome.Note}.", "debug");
                    return;
                }

                // One batch request, capped like the game client caps it: by
                // the chances left, by what the technology still needs, and
                // by what the account can pay (one donation also spends
                // city resources).
                var count = (uint)chances;
                if (remainingDonations.HasValue)
                    count = Math.Min(count, remainingDonations.Value);
                if (AllianceTechCatalog.Find(target) is { } definition &&
                    definition.Level(nextLevel) is { } levelRow &&
                    levelRow.ResourceAmount > 0)
                {
                    if (BasicResourceAmount(levelRow.ResourceId) is { } owned)
                        count = Math.Min(count, (uint)(owned / levelRow.ResourceAmount));
                    if (!isSkill && levelRow.DonationProgress > 0)
                    {
                        var points = snapshot.Techs.GetValueOrDefault(target)?.Points ?? 0;
                        var missing = levelRow.DonationProgress - points;
                        if (missing <= 0)
                        {
                            unavailable.Add(target);
                            continue;
                        }

                        var needed = (uint)Math.Ceiling(missing / (double)levelRow.ResourceAmount);
                        count = Math.Min(count, needed);
                    }
                }

                if (count == 0)
                {
                    Log($"Alliance Technology: not enough resources to donate to technology #{target}; skipping it this pass.", "debug");
                    unavailable.Add(target);
                    continue;
                }

                attempts++;
                var reply = AwaitAllianceTechStep(
                    () => Protocol.BuildGuildTechDonateRequest(target, nextLevel, isSkill, count),
                    reply => reply.Info is null &&
                             (reply.Donate is null || reply.Donate.TechId == target || reply.Donate.TechId == 0));
                if (reply?.Donate is not { } result)
                {
                    outcome.Errors++;
                    outcome.Error = "donation reply timed out";
                    return;
                }

                if (result.ErrorCode == 0)
                {
                    var used = result.RealUseNorDonateCnt;
                    outcome.Donated += (int)used;
                    if (remainingDonations.HasValue)
                        remainingDonations = used >= remainingDonations.Value ? 0 : remainingDonations.Value - used;
                    outcome.LastTechId = target;
                    outcome.LastIsSkill = isSkill;
                    var techName = AllianceTechCatalog.NameOf(target);
                    _stats.NoteAllianceTechDonation(
                        target, techName, nextLevel, isSkill, used, DateTime.UtcNow);
                    Log($"Alliance Technology: donated {used} chance(s) to {techName} (#{target}, level {nextLevel}{(isSkill ? ", skill" : "")}).", "debug");
                    if (used == 0)
                        unavailable.Add(target); // accepted but spent nothing: force a fresh target next round
                }
                else if (result.ErrorCode == 1302)
                {
                    outcome.Note = "not in an alliance";
                    return;
                }
                else if (result.ErrorCode == 1357)
                {
                    outcome.ChancesLeft = 0;
                    return; // the server says no chances are left
                }
                else if (result.ErrorCode == 1360 && levelRefreshed.Add(target))
                {
                    // Our level view is stale: ask the server for this
                    // technology's real level and retry it next round.
                    var infoReply = AwaitAllianceTechStep(
                        () => Protocol.BuildGuildTechInfoRequest(target),
                        reply => reply.Donate is null &&
                                 (reply.Info is null || reply.Info.TechId == target));
                    if (infoReply?.Info is null)
                        unavailable.Add(target);
                }
                else if (result.ErrorCode == 1368 && skillFlipped.Add(target))
                {
                    // The skill flag was wrong for this technology: flip it and retry.
                    skillOverrides[target] = !isSkill;
                }
                else if (result.ErrorCode is 1358 or 1359 or 1361 or 1362 or 1369 or 1370 or 1371)
                {
                    // Prerequisite missing, being researched, level max,
                    // donations full, or a skill state: expected refusals.
                    // This technology is out for the rest of the pass; the
                    // next candidate gets the chances.
                    unavailable.Add(target);
                    Log($"Alliance Technology: donation to #{target} refused (error {result.ErrorCode}).", "debug");
                }
                else
                {
                    outcome.Errors++;
                    unavailable.Add(target);
                    Log($"Alliance Technology: donation to #{target} failed (error {result.ErrorCode}).", "debug");
                }

                Thread.Sleep(250);
            }
        }

        private void HandleGuildTechData(byte[] body)
        {
            try
            {
                if (Protocol.ParseGuildTechDataNotice(body) is { } snapshot)
                {
                    lock (_guildTechLock)
                    {
                        _guildTechInfos.Clear();
                        foreach (var pair in snapshot.Techs)
                            _guildTechInfos[pair.Key] = pair.Value;
                        _guildTechSkills.Clear();
                        foreach (var pair in snapshot.Skills)
                            _guildTechSkills[pair.Key] = pair.Value;
                        _guildTechRecommendedId = snapshot.RecommendedTechId;
                        _guildTechRecommendedIsSkill = snapshot.RecommendedIsSkill;
                        _guildTechResearchTechId = snapshot.ResearchTechId;
                        _guildTechUsingSkillId = snapshot.UsingSkillTechId;
                        _guildTechSkillEndTime = snapshot.SkillEndTime;
                        _guildTechSnapshotReceived = true;
                    }
                }
            }
            catch (ProtocolError exception)
            {
                Log($"Could not decode the alliance technology state: {exception.Message}", "debug");
            }
        }

        private void HandleGuildTechDonateData(byte[] body)
        {
            try
            {
                if (Protocol.ParseGuildTechDonateDataNotice(body) is { } info)
                {
                    lock (_guildTechLock)
                        _guildTechDonateInfo = info;
                }
            }
            catch (ProtocolError exception)
            {
                Log($"Could not decode the donation chances: {exception.Message}", "debug");
            }
        }

        private void HandleGuildTechDailyRefresh(byte[] body)
        {
            try
            {
                var (info, _) = Protocol.ParseGuildTechDailyRefreshNotice(body);
                if (info is not null)
                {
                    lock (_guildTechLock)
                        _guildTechDonateInfo = info;
                }
            }
            catch (ProtocolError exception)
            {
                Log($"Could not decode the daily donation refresh: {exception.Message}", "debug");
            }
        }

        private void HandleGuildTechRecommend(byte[] body)
        {
            try
            {
                var (techId, isSkill) = Protocol.ParseGuildTechRecommendNotice(body);
                lock (_guildTechLock)
                {
                    _guildTechRecommendedId = techId;
                    _guildTechRecommendedIsSkill = isSkill;
                }
            }
            catch (ProtocolError exception)
            {
                Log($"Could not decode the recommended technology: {exception.Message}", "debug");
            }
        }

        private void HandleGuildTechInfoUpdate(byte[] body)
        {
            try
            {
                var update = Protocol.ParseGuildTechInfoUpdateNotice(body);
                lock (_guildTechLock)
                {
                    if (update.TechId != 0 && update.TechInfo is { } techInfo)
                    {
                        _guildTechInfos[update.TechId] = techInfo;
                    }

                    if (update.TechId != 0 && update.SkillInfo is { } skillInfo)
                    {
                        _guildTechSkills[update.TechId] = skillInfo;
                    }

                    if (update.ResearchTechId != 0)
                        _guildTechResearchTechId = update.ResearchTechId;
                    if (update.UsingSkillTechId != 0)
                    {
                        _guildTechUsingSkillId = update.UsingSkillTechId;
                        _guildTechSkillEndTime = update.SkillEndTime;
                    }
                }
            }
            catch (ProtocolError exception)
            {
                Log($"Could not decode the technology update: {exception.Message}", "debug");
            }
        }

        private void StoreGuildTechDonateReply(GuildTechDonateReplyResult result)
        {
            lock (_guildTechLock)
            {
                if (result.DonateInfo is { } donateInfo)
                    _guildTechDonateInfo = donateInfo;
                if (result.TechId != 0 && result.TechInfo is { } techInfo)
                    _guildTechInfos[result.TechId] = techInfo;
                if (result.TechId != 0 && result.SkillInfo is { } skillInfo)
                    _guildTechSkills[result.TechId] = skillInfo;
            }
        }

        private void HandleGuildGiftData(byte[] body)
        {
            try
            {
                UpsertGuildGifts(Protocol.ParseGuildGiftDataNotice(body));
            }
            catch (ProtocolError exception)
            {
                Log($"Could not decode the alliance gift list: {exception.Message}", "debug");
            }
        }

        private void HandleGuildGiftInfoUpdate(byte[] body)
        {
            try
            {
                UpsertGuildGifts(Protocol.ParseGuildGiftInfoUpdateNotice(body));
            }
            catch (ProtocolError exception)
            {
                Log($"Could not decode the alliance gift update: {exception.Message}", "debug");
            }
        }

        private void UpsertGuildGifts(IReadOnlyList<(uint Type, GuildGiftEntry Entry)> gifts)
        {
            if (gifts.Count == 0)
                return;
            lock (_giftStateLock)
            {
                foreach (var (type, entry) in gifts)
                    _guildGifts[entry.UniqueId] = (type, entry);
            }
        }

        private void HandlePlayerAllActivity(byte[] body)
        {
            try
            {
                var tasks = Protocol.ParsePlayerAllActivityNotice(body);
                if (tasks.Count == 0)
                    return;
                lock (_giftStateLock)
                {
                    foreach (var (activityId, subId, task) in tasks)
                    {
                        if (!_activityTasks.TryGetValue((activityId, subId), out var map))
                            _activityTasks[(activityId, subId)] = map = new Dictionary<uint, uint>();
                        map[task.TaskId] = task.Status;
                    }
                }
            }
            catch (ProtocolError exception)
            {
                Log($"Could not decode the activity listing: {exception.Message}", "debug");
            }
        }

        private void HandlePlayerActivityTaskUpdate(byte[] body)
        {
            try
            {
                var (activityId, subId, task) = Protocol.ParsePlayerActivityTaskUpdateNotice(body);
                if (task is null || activityId == 0)
                    return;
                lock (_giftStateLock)
                {
                    if (!_activityTasks.TryGetValue((activityId, subId), out var map))
                        _activityTasks[(activityId, subId)] = map = new Dictionary<uint, uint>();
                    map[task.TaskId] = task.Status;
                }
            }
            catch (ProtocolError exception)
            {
                Log($"Could not decode the activity task update: {exception.Message}", "debug");
            }
        }

        private void HandleNewMallAllActivityTasks(byte[] body)
        {
            try
            {
                var activities = Protocol.ParseNewMallAllActivityTaskDataNotify(body);
                if (activities.Count == 0)
                    return;
                lock (_giftStateLock)
                {
                    foreach (var (activityId, tasks) in activities)
                        _mallActivities[activityId] = tasks;
                }
            }
            catch (ProtocolError exception)
            {
                Log($"Could not decode the shop task listing: {exception.Message}", "debug");
            }
        }

        private void HandleNewMallActivityTask(byte[] body)
        {
            try
            {
                if (Protocol.ParseNewMallActivityTaskDataNotify(body) is { } parsed)
                {
                    lock (_giftStateLock)
                        _mallActivities[parsed.ActivityId] = parsed.Tasks;
                }
            }
            catch (ProtocolError exception)
            {
                Log($"Could not decode the shop task update: {exception.Message}", "debug");
            }
        }

        private bool RequestFarmMap(GameClient game)
        {
            ulong regionId;
            uint kingdomId;
            long x;
            long y;
            bool ready;
            lock (_farmLock)
            {
                regionId = _farmRegionId;
                kingdomId = _farmKingdomId;
                x = _farmCastleX;
                y = _farmCastleY;
                ready = regionId != 0 && kingdomId != 0 && _farmHasCastlePosition;
            }

            if (!ready)
            {
                // D7: never wait silently. After 60s of nothing, say exactly why.
                if (_farmWaitingMapSinceUtc == DateTime.MinValue)
                    _farmWaitingMapSinceUtc = DateTime.UtcNow;
                else if (DateTime.UtcNow - _farmWaitingMapSinceUtc >= TimeSpan.FromSeconds(60) && !_farmMapUnknownReported)
                {
                    _farmMapUnknownReported = true;
                    var missing = regionId == 0 ? "the world region (0x2BBB IntoRegionNotice was not received)"
                        : !_farmHasCastlePosition ? "this account's castle position"
                        : "the world kingdom";
                    Log($"Auto Farm: waiting for {missing} for over a minute; Auto Farm cannot find nodes. " +
                        "Reconnect to retry.", "warn");
                    EmitAutoFarmStatus("error", detail:
                        $"The game did not provide {missing} for this session, so Auto Farm cannot find nodes. " +
                        "Reconnect the account to retry the world handshake.");
                }

                if (DateTime.UtcNow - _farmLastMapNoticeUtc >= TimeSpan.FromMinutes(1))
                {
                    _farmLastMapNoticeUtc = DateTime.UtcNow;
                    EmitAutoFarmStatus("waiting_map");
                }
                return false;
            }

            _farmWaitingMapSinceUtc = DateTime.MinValue;
            _farmMapUnknownReported = false;

            _farmMapRefresh.NoteRequest();
            _farmLastMapRequestUtc = DateTime.UtcNow;
            game.Send(Protocol.BuildViewMapRequest(regionId, kingdomId, x, y));
            switch (_farmMapRefresh.AwaitOutcome(TimeSpan.FromSeconds(5)))
            {
                case FarmMapRefreshResult.Success:
                    lock (_farmLock)
                        _farmNodes.EvictStale(DateTime.UtcNow);
                    return true;
                case FarmMapRefreshResult.Rejected:
                    _farmLastMapRejectionUtc = DateTime.UtcNow;
                    _farmLastMapError = _farmMapRefresh.LastErrorCode;
                    Log($"Map refresh rejected by the server (error {_farmLastMapError}); " +
                        "the farm will not dispatch on stale data.", "warn");
                    if (DateTime.UtcNow - _farmLastMapNoticeUtc >= TimeSpan.FromMinutes(1))
                    {
                        _farmLastMapNoticeUtc = DateTime.UtcNow;
                        EmitAutoFarmStatus("waiting_map",
                            detail: $"The server rejected the map refresh (error {_farmLastMapError}); keeping the old map and retrying.");
                    }

                    return false;
                default:
                    Log("The server did not answer the map refresh in time; the farm will not dispatch on stale data.", "warn");
                    return false;
            }
        }

        /// <summary>Whether the slot is inside its unknown-outcome quarantine. Caller holds _farmLock.</summary>
        private bool IsFarmOutcomeUnknownLocked(int slotIndex) =>
            _farmOutcomeUnknownSinceUtc.ContainsKey(slotIndex);

        /// <summary>
        /// The moment the slot's quarantine auto-expires and it may probe with
        /// a fresh dispatch. Caller holds _farmLock.
        /// </summary>
        private DateTime? FarmOutcomeUnknownRecoveryAtLocked(int slotIndex) =>
            _farmOutcomeUnknownSinceUtc.TryGetValue(slotIndex, out var since)
                ? since.Add(FarmOutcomeUnknownRecoveryWindow)
                : null;

        /// <summary>Mark a slot's dispatch outcome unknown, measured from its dispatch time. Caller holds _farmLock.</summary>
        private void MarkFarmOutcomeUnknownLocked(int slotIndex, DateTime dispatchAtUtc) =>
            _farmOutcomeUnknownSinceUtc[slotIndex] = dispatchAtUtc;

        /// <summary>Clear a slot's unknown-outcome quarantine (evidence arrived, window expired, or reconnect). Caller holds _farmLock.</summary>
        private void ClearFarmOutcomeUnknownLocked(int slotIndex) =>
            _farmOutcomeUnknownSinceUtc.Remove(slotIndex);

        private bool ReconcileFarmSlot(AutoFarmSlotPayload slot)
        {
            var now = DateTime.UtcNow;
            string? returnedDetail = null;
            string? lostDetail = null;
            string? blockedDetail = null;
            // Emits/logs are deferred until _farmLock is released: _emit runs
            // the UI subscriber synchronously, and a slow subscriber must not
            // stall the reader thread (which needs _farmLock) behind it.
            string? deferredStatus = null;
            AutoFarmSlotPayload? deferredSlot = null;
            WorldEntity? deferredTarget = null;
            string? deferredDetail = null;
            bool deferredIncludeFormation = true;
            bool deferredHandled = false;
            var deferredLogs = new List<(string Message, string Level)>();
            lock (_farmLock)
            {
                if (_farmTargets.TryGet(slot.Index, out var current) && current is not null)
                {
                    FarmTargetVerdict verdict;
                    if (_farmNodes.TryGet(current.EntityId, out var currentNode) && currentNode is not null)
                        verdict = current.ObserveNode(currentNode, now, _farmTargets.Durations);
                    else
                        verdict = current.ObserveMissing(now, _farmTargets.Durations);

                    switch (verdict)
                    {
                        case FarmTargetVerdict.Activated:
                            current.ActiveReported = true;
                            if (currentNode is not null)
                                LearnFarmMarchSpeedLocked(current, currentNode);
                            deferredStatus = "active";
                            deferredSlot = current.Slot;
                            deferredTarget = current.Target;
                            deferredIncludeFormation = false;
                            deferredHandled = true;
                            break;
                        case FarmTargetVerdict.StillActive:
                            if (!current.ActiveReported)
                            {
                                current.ActiveReported = true;
                                deferredStatus = "active";
                                deferredSlot = current.Slot;
                                deferredTarget = current.Target;
                                deferredIncludeFormation = false;
                            }

                            deferredHandled = true;
                            break;
                        case FarmTargetVerdict.AwaitingArrival:
                            if (ShouldReportFarmIssue(slot.Index))
                            {
                                deferredStatus = "pending_confirm";
                                deferredSlot = current.Slot;
                                deferredTarget = current.Target;
                                deferredDetail = "March acknowledged by the server; waiting for it to reach the node.";
                            }

                            deferredHandled = true;
                            break;
                        case FarmTargetVerdict.EnteredReturning:
                            deferredStatus = "returning";
                            deferredSlot = current.Slot;
                            deferredTarget = current.Target;
                            deferredDetail = "The node is depleted; the march is on its way back.";
                            deferredHandled = true;
                            break;
                        case FarmTargetVerdict.StillReturning:
                            deferredHandled = true;
                            break;
                        case FarmTargetVerdict.Returned:
                            _farmTargets.Resolve(slot.Index, returned: true, now, EstimateFarmTravelLocked(current));
                            ArmHumanSimWait(slot.Index, now);
                            returnedDetail =
                                "March returned; searching for the next nearest free node.";
                            break;
                        case FarmTargetVerdict.LostNodeGone:
                            _farmTargets.Resolve(slot.Index, returned: false, now, EstimateFarmTravelLocked(current));
                            // The march did not return, but the slot is about
                            // to re-dispatch: the human simulator paces it the
                            // same way, on top of the walk-home hold.
                            ArmHumanSimWait(slot.Index, now);
                            lostDetail =
                                "The target node is gone from the map view (depleted or despawned); re-dispatching to another node.";
                            break;
                        case FarmTargetVerdict.LostUnknown:
                            _farmTargets.Remove(slot.Index);
                            // Outcome unknown for THIS slot only: the march might
                            // exist on that node, so it is quarantined briefly —
                            // measured from its dispatch, which by now is already
                            // older than the recovery window, so the next
                            // reconcile pass first re-checks adoption (its own
                            // occupied node) and then probes with a fresh
                            // dispatch. The other slots keep farming throughout,
                            // and no reconnect is ever required.
                            MarkFarmOutcomeUnknownLocked(slot.Index, current.SentAtUtc);
                            blockedDetail =
                                "No occupied sighting of the march within 15 minutes; this slot will re-check the map and resume farming on its own.";
                            break;
                        default:
                            deferredHandled = true;
                            break;
                    }
                }

                // A march the server already stands behind on this node (for
                // example dispatched before a reconnect) is adopted as the
                // slot's target instead of marching twice. Skipped when this
                // pass already resolved the slot above, and when the node is
                // the one this slot resolved within the last 3 minutes —
                // that occupied sighting is the slot's OWN finishing march
                // (the sync still shows it occupied right after the resolve),
                // not a pre-existing march; adopting it reset the walk-home
                // travel to zero and walked straight into a 5017 (live-verified).
                if (returnedDetail is null && lostDetail is null && blockedDetail is null &&
                    !_farmTargets.Contains(slot.Index) &&
                    _farmPlayerId != 0)
                {
                    var used = _farmTargets.TargetedIds;
                    var activeNode = _farmNodes.Values.FirstOrDefault(node =>
                        !used.Contains(node.EntityId) &&
                        node.Kind == Protocol.CollectEntityKind &&
                        node.PlayerId == _farmPlayerId &&
                        node.IsOccupied &&
                        !_farmTargets.RecentlyResolvedNode(slot.Index, node.EntityId, now, TimeSpan.FromMinutes(3)) &&
                        NodeMatches(node, slot));
                    if (activeNode is not null)
                    {
                        _farmTargets.Adopt(slot.Index, activeNode.EntityId, slot, activeNode, now);
                        // Conclusive evidence: the slot's own march is standing
                        // on this node. Whatever the earlier dispatch reply
                        // (or its absence) said, the outcome is now known —
                        // clear any unknown-outcome quarantine and farm on.
                        if (IsFarmOutcomeUnknownLocked(slot.Index))
                        {
                            ClearFarmOutcomeUnknownLocked(slot.Index);
                            deferredLogs.Add(($"Auto Farm slot {slot.Index + 1}: found its own march gathering; " +
                                "the unknown outcome is resolved and the slot resumes farming without a reconnect.", "warn"));
                        }

                        deferredStatus = "active";
                        deferredSlot = slot;
                        deferredTarget = activeNode;
                        deferredIncludeFormation = false;
                        deferredHandled = true;
                    }
                }

                // No conclusive sighting of this slot's own march. Its
                // unknown-outcome quarantine is time-boxed: inside the window
                // the slot waits (reported, not silent); once the window
                // passes it clears itself and falls through to a fresh
                // dispatch — the server's busy-army rejections (5017/5043)
                // and their retry ladders guard the probe if the march is
                // in fact still out. The cycle never sleeps and no
                // reconnect is required; only a user Stop ends it.
                if (returnedDetail is null && lostDetail is null && blockedDetail is null &&
                    !_farmTargets.Contains(slot.Index) &&
                    IsFarmOutcomeUnknownLocked(slot.Index))
                {
                    var recoveryAt = FarmOutcomeUnknownRecoveryAtLocked(slot.Index);
                    if (recoveryAt is { } at && now >= at)
                    {
                        ClearFarmOutcomeUnknownLocked(slot.Index);
                        deferredLogs.Add(($"Auto Farm slot {slot.Index + 1}: no conclusive march sighting within the " +
                            $"{(int)FarmOutcomeUnknownRecoveryWindow.TotalMinutes}-minute recovery window; " +
                            "resuming automatically with a fresh dispatch (no reconnect needed).", "warn"));
                    }
                    else
                    {
                        blockedDetail =
                            $"The outcome of this slot's gathering request is still unknown; " +
                            $"it resumes automatically at {recoveryAt?.ToLocalTime():HH:mm:ss} if no march sighting arrives first.";
                    }
                }
            }

            foreach (var (message, level) in deferredLogs)
                Log(message, level);
            if (deferredStatus is not null)
                EmitAutoFarmStatus(deferredStatus, deferredSlot, deferredTarget,
                    detail: deferredDetail, includeFormation: deferredIncludeFormation);
            if (deferredHandled)
                return true;

            if (returnedDetail is not null)
            {
                EmitAutoFarmStatus("returned", slot, detail: returnedDetail);
                return false;
            }

            if (lostDetail is not null)
            {
                if (ShouldReportFarmIssue(slot.Index))
                    EmitAutoFarmStatus("lost", slot, detail: lostDetail);
                return false;
            }

            if (blockedDetail is not null)
            {
                if (ShouldReportFarmIssue(slot.Index))
                    EmitAutoFarmStatus("blocked", slot, detail: blockedDetail);
                return true;
            }

            return false;
        }

        /// <summary>
        /// The human simulator arms its pause: after this march returns (or its
        /// node vanishes and the slot re-dispatches), the next dispatch waits a
        /// random 5–30 s. No-op when the plan runs with the simulator off.
        /// Called with <see cref="_farmLock"/> held.
        /// </summary>
        private void ArmHumanSimWait(int slotIndex, DateTime now)
        {
            if (_farmPlan is not { HumanSimulate: true })
                return;
            _farmHumanSimDispatchAt[slotIndex] = now.AddSeconds(
                Random.Shared.Next(HumanSimWaitMinSeconds, HumanSimWaitMaxSeconds + 1));
        }

        private void DispatchFarmSlot(GameClient game, AutoFarmSlotPayload slot)
        {
            WorldEntity? target;
            long castleX;
            long castleY;
            ulong regionId;
            // Snapshot the research state before taking _farmLock (the tech
            // table lives under _growUpLock; never nest the two). Unknown
            // state (no AllTechNotice yet this session) must not filter —
            // only a positively-known missing technology locks a node out.
            bool techKnown;
            Dictionary<uint, uint> techSnapshot;
            lock (_growUpLock)
            {
                techKnown = _techKnown;
                techSnapshot = new Dictionary<uint, uint>(_techLevels);
            }
            bool ScienceUnlocked(WorldEntity node) =>
                !techKnown
                || node.ResourceConfigId is not uint configId
                || FarmCatalog.NodeByConfigId(configId) is not { RequestScience: > 0 } definition
                || techSnapshot.GetValueOrDefault(definition.RequestScience) > 0;
            lock (_farmLock)
            {
                castleX = _farmCastleX;
                castleY = _farmCastleY;
                regionId = _farmRegionId;
                if (regionId == 0 || !_farmHasCastlePosition)
                    return;
                var now = DateTime.UtcNow;
                if (_farmTargets.IsCoolingDown(slot.Index, now))
                {
                    if (ShouldReportFarmIssue(slot.Index))
                    {
                        var retryText = _farmTargets.RetryAtUtc(slot.Index) is { } retryAt
                            ? retryAt.ToLocalTime().ToString("HH:mm:ss")
                            : "?";
                        EmitAutoFarmStatus("blocked", slot,
                            detail: _farmTargets.CooldownKind(slot.Index) == FarmCooldownKind.WalkHome
                                ? $"Slot is waiting for its march to walk home; retrying at {retryText}."
                                : $"Slot is backing off after a server rejection; retrying at {retryText}.");
                    }
                    return;
                }

                // The human simulator: after a march returns, the next dispatch
                // waits a random 5–30 s so the account's rhythm looks like a
                // person playing. The wait rides on top of the walk-home hold.
                if (_farmPlan is { HumanSimulate: true } &&
                    _farmHumanSimDispatchAt.TryGetValue(slot.Index, out var humanDispatchAt) &&
                    now < humanDispatchAt)
                {
                    if (ShouldReportFarmIssue(slot.Index))
                        EmitAutoFarmStatus("human_wait", slot,
                            detail: $"next dispatch ≈ {humanDispatchAt.ToLocalTime():HH:mm:ss}");
                    return;
                }

                // The previous march is still out (no home evidence yet): the
                // hero and troops are busy no matter what the node sync or
                // the walk-home timer says, so asking again only earns a
                // 5017/5043 rejection. The home stop (or the collect report)
                // releases the slot immediately; BusyUntilUtc is the fallback
                // bound that only fires when that evidence was missed.
                if (_farmMarchBusy.TryGetValue(slot.Index, out var busyMarch))
                {
                    if (now < busyMarch.BusyUntilUtc)
                    {
                        if (ShouldReportFarmIssue(slot.Index))
                            EmitAutoFarmStatus("waiting_march_home", slot,
                                detail: $"The previous march is still out; the next dispatch waits until it is home (at the latest {busyMarch.BusyUntilUtc.ToLocalTime():HH:mm:ss}).");
                        return;
                    }

                    _farmMarchBusy.Remove(slot.Index);
                    Log($"Auto Farm slot {slot.Index + 1}: the previous march's busy-until bound passed " +
                        "without home evidence; releasing the slot.", "debug");
                }

                // Server march-queue gate: the plan's SlotLimit is the
                // castle/VIP queue the server enforces. Count every slot the
                // server still holds a march for (busy gate or live target);
                // dispatching into a full queue only earns a rejection. The
                // MarchRemoveNotice (0x2794) releases entries the moment the
                // server frees the slot, so this gate tracks the server
                // rather than the walk-home estimate.
                var queueLimit = _farmPlan?.SlotLimit ?? 0;
                if (queueLimit > 0)
                {
                    var occupiedSlots = new HashSet<int>(_farmMarchBusy.Keys);
                    occupiedSlots.UnionWith(_farmTargets.Targets.Select(active => active.Slot.Index));
                    if (occupiedSlots.Count >= queueLimit && !occupiedSlots.Contains(slot.Index))
                    {
                        if (ShouldReportFarmIssue(slot.Index))
                            EmitAutoFarmStatus("waiting_march_home", slot,
                                detail: $"All {queueLimit} march slots are out; this dispatch waits for a server slot to free.");
                        return;
                    }
                }

                var used = _farmTargets.ExcludedIds(now);
                // Level 0: the nearest node of the chosen resource type wins,
                // whatever level the game spawned it at (levels 1-7 exist).
                // Nodes whose RequestScience technology is not researched
                // are locked by the game itself and never targeted.
                target = FarmCatalog.NearestFreeNode(
                    _farmNodes.Values, slot.Resource, level: 0, castleX, castleY, used, ScienceUnlocked);
                if (target is not null && target.RemainingResource is null)
                    Log($"Auto Farm slot {slot.Index + 1}: no known-stock node matched; " +
                        $"targeting node {target.EntityId} with unknown remaining stock (config {target.ResourceConfigId} level {target.ResourceLevel}).",
                        "debug");
            }

            if (target is null)
            {
                if (DateTime.UtcNow - _farmLastNoNodeNoticeUtc >= TimeSpan.FromMinutes(1))
                {
                    _farmLastNoNodeNoticeUtc = DateTime.UtcNow;
                    EmitAutoFarmStatus("no_free_node", slot);
                }
                return;
            }

            lock (_farmLock)
            {
                if (IsFarmOutcomeUnknownLocked(slot.Index))
                {
                    // Bounded quarantine only: ReconcileFarmSlot clears it on
                    // conclusive evidence or when the recovery window passes,
                    // so this is a wait, never a dead end.
                    var recoveryAt = FarmOutcomeUnknownRecoveryAtLocked(slot.Index);
                    if (ShouldReportFarmIssue(slot.Index))
                        EmitAutoFarmStatus("blocked", slot,
                            detail: $"No confirmed server result for this slot's gathering request yet; it resumes automatically{(recoveryAt is { } at ? $" at {at.ToLocalTime():HH:mm:ss}" : "")} if no march sighting arrives first.");
                    return;
                }
            }

            HeroRecord? hero1;
            HeroRecord? hero2 = null;
            ulong ownedTroops;
            ulong ownedVehicles = 0;
            AutoFarmSlotPayload[] activeSlots;
            lock (_farmLock)
                activeSlots = _farmTargets.Targets
                    .Where(active => active.Slot.Index != slot.Index)
                    .Select(active => active.Slot)
                    .ToArray();

            if (activeSlots.Any(active =>
                    active.Hero1 == slot.Hero1 ||
                    (slot.Hero2 != 0 && (active.Hero1 == slot.Hero2 || active.Hero2 == slot.Hero2)) ||
                    (active.Hero2 != 0 && active.Hero2 == slot.Hero1)))
            {
                if (ShouldReportFarmIssue(slot.Index))
                    EmitAutoFarmStatus("waiting_formation", slot);
                return;
            }

            lock (_bountyLock)
            {
                hero1 = _heroes.FirstOrDefault(hero => hero.Id == slot.Hero1);
                if (slot.Hero2 != 0)
                    hero2 = _heroes.FirstOrDefault(hero => hero.Id == slot.Hero2);
                ownedTroops = _troops.FirstOrDefault(troop => troop.Id == slot.TroopId)?.Count ?? 0;
                if (slot.VehicleId != 0 && slot.VehicleId != slot.TroopId)
                    ownedVehicles = _troops.FirstOrDefault(troop => troop.Id == slot.VehicleId)?.Count ?? 0;
            }

            var troopCount = slot.TroopCountForDispatch;
            if (hero1 is null || (slot.Hero2 != 0 && hero2 is null) ||
                troopCount > ownedTroops || troopCount > uint.MaxValue)
            {
                if (ShouldReportFarmIssue(slot.Index))
                    EmitAutoFarmStatus("error", slot,
                        detail: "The selected hero or troop count is not available in the current roster.");
                return;
            }

            var reservedTroops = activeSlots
                .Where(active => active.TroopId == slot.TroopId)
                .Aggregate(0UL, (total, active) => total + active.TroopCount);
            if (troopCount > ownedTroops - Math.Min(ownedTroops, reservedTroops))
            {
                if (ShouldReportFarmIssue(slot.Index))
                    EmitAutoFarmStatus("waiting_formation", slot);
                return;
            }

            // The vehicle square holds one of two different things:
            // * a troop-type vehicle (consumable Type-4 stack): one unit rides
            //   inside the army troops list, reserved like any other stack;
            // * a special Custom Hub vehicle (config 30000-30012): permanent,
            //   reusable in every march, sent as the scalar VehicleId field
            //   outside the army — but only when this account actually owns it.
            // Anything else (or a special vehicle this account does not own,
            // e.g. a plan copied from an account with the Custom Hub) is
            // dropped for this march instead of failing the dispatch with
            // server error 16605 on every retry.
            var troops = new List<(uint TroopId, ulong Count)>();
            uint specialVehicleId = 0;
            uint effectiveVehicleId = 0;
            bool vehicleDisabled;
            lock (_farmLock)
                vehicleDisabled = _farmVehicleDisabledSlots.Contains(slot.Index);
            if (slot.VehicleId != 0 && slot.VehicleId == slot.TroopId)
            {
                effectiveVehicleId = slot.VehicleId;
            }
            else if (slot.VehicleId != 0 && !vehicleDisabled)
            {
                if (FarmCatalog.IsSpecialVehicle(slot.VehicleId))
                {
                    bool owned;
                    bool known;
                    lock (_bountyLock)
                    {
                        known = _specialVehiclesKnown;
                        owned = _specialVehicles.Contains(slot.VehicleId);
                    }

                    if (owned)
                    {
                        specialVehicleId = slot.VehicleId;
                        effectiveVehicleId = slot.VehicleId;
                    }
                    else if (ShouldReportFarmIssue(slot.Index))
                    {
                        Log($"Slot {slot.Index + 1}: special vehicle {slot.VehicleId} is not owned by this account" +
                            (known ? string.Empty : " (owned-vehicle list not received yet)") +
                            "; marching without a vehicle.", "warn");
                    }
                }
                else if (FarmCatalog.IsVehicle(slot.VehicleId))
                {
                    var reservedVehicles = activeSlots
                        .Where(active => active.VehicleId == slot.VehicleId && active.VehicleId != active.TroopId)
                        .Aggregate(0UL, (total, active) => total + 1);
                    if (ownedVehicles <= reservedVehicles)
                    {
                        if (ShouldReportFarmIssue(slot.Index))
                            EmitAutoFarmStatus("waiting_formation", slot);
                        return;
                    }

                    troops.Add((slot.VehicleId, 1));
                    effectiveVehicleId = slot.VehicleId;
                }
                else if (ShouldReportFarmIssue(slot.Index))
                {
                    Log($"Slot {slot.Index + 1}: vehicle {slot.VehicleId} is neither a troop vehicle nor a known " +
                        "special vehicle; marching without a vehicle.", "warn");
                }
            }

            troops.Add((slot.TroopId, troopCount));
            var request = Protocol.BuildCreateMarchRequest(
                target.X,
                target.Y,
                target.EntityId,
                regionId,
                hero1.Id,
                hero1.Level,
                hero1.Awakened,
                hero2?.Id ?? 0,
                hero2?.Level ?? 0,
                hero2?.Awakened ?? false,
                troops,
                specialVehicleId,
                hero1.SkinId, hero1.BattlePower, hero2?.SkinId ?? 0, hero2?.BattlePower ?? 0);

            // The plan no longer pins a node level (nearest node of the chosen
            // resource type wins), so the statuses report the real level of the
            // node the march actually goes to.
            var dispatchedLevel = target.ResourceConfigId is uint targetConfig &&
                                  FarmCatalog.NodeByConfigId(targetConfig) is { } targetDefinition
                ? targetDefinition.Level
                : slot.NodeLevel;
            var dispatchedSlot = new AutoFarmSlotPayload
            {
                Index = slot.Index,
                Enabled = slot.Enabled,
                Resource = slot.Resource,
                NodeLevel = dispatchedLevel,
                Hero1 = slot.Hero1,
                Hero2 = slot.Hero2,
                VehicleId = effectiveVehicleId,
                TroopId = slot.TroopId,
                TroopCount = troopCount,
                TargetPercent = 100
            };

            // The whole dispatch (register target → drain stale replies → send →
            // await this request's 0x278F) is serialized per account: two slots
            // can never consume each other's reply.
            lock (_farmDispatchLock)
            {
                FarmTargetMachine farmTarget;
                lock (_farmLock)
                {
                    if (_farmTargets.Contains(slot.Index))
                        return;
                    farmTarget = _farmTargets.Begin(slot.Index, target.EntityId, dispatchedSlot, target, DateTime.UtcNow);
                }

                try
                {
                    // D4: drop anything queued before this send; a reply taken after it is this dispatch's.
                    var discarded = _farmReplyGate.DiscardStale();
                    if (discarded > 0)
                        Log($"Discarding {discarded} stale create-march {(discarded == 1 ? "reply" : "replies")} before dispatching slot {slot.Index + 1}.", "warn");

                    game.Send(request);
                    // The server's create-march reply can legitimately lag:
                    // a dispatch sent while the previous march was still
                    // walking home was answered ~17 s later, once that march
                    // landed (live-verified 2026-12-08). 12 s was too tight
                    // and the timeout then killed the whole farm worker.
                    var reply = _farmReplyGate.AwaitNext(TimeSpan.FromSeconds(30));
                    if (reply is null)
                    {
                        // This dispatch may still answer late; the gate discards
                        // that stale reply ahead of the next dispatch's genuine
                        // one instead of letting it confirm the wrong slot.
                        _farmReplyGate.ExpectStale();
                        // D4: no fresh reply attributable to this request — the outcome is UNKNOWN, never a success.
                        // Unknown for THIS slot only (the other slots keep
                        // farming); a late reply is discarded by the next
                        // dispatch's stale-drain, and if the march was in
                        // fact accepted the adoption path picks it up. The
                        // quarantine is time-boxed from this dispatch: with
                        // no sighting by then, the slot re-probes on its own
                        // — it never waits for a reconnect or the user.
                        lock (_farmLock)
                        {
                            _farmTargets.Remove(slot.Index);
                            MarkFarmOutcomeUnknownLocked(slot.Index, DateTime.UtcNow);
                        }
                        Log($"Slot {slot.Index + 1}: the server did not answer the gathering request within 30s; " +
                            "this slot's march outcome is unknown for now — it resumes automatically (the other slots keep farming).", "warn");
                        EmitAutoFarmStatus("blocked", dispatchedSlot, target,
                            $"The server did not reply to the gathering request; this slot's outcome is unknown and it resumes automatically by {DateTime.UtcNow.Add(FarmOutcomeUnknownRecoveryWindow).ToLocalTime():HH:mm:ss} if no march sighting arrives first.");
                        return;
                    }

                    if (!reply.Success)
                    {
                        // Server rejection: the ladder backs this slot off, keyed by the error class.
                        // Errors 5017/5043 are the busy-army classes: 5017 refuses the formation
                        // itself (a hero already leading another march — verified live), 5043 fires
                        // when the slot's troops are still inside their previous march (the troop
                        // counterpart of the same check). Both say nothing about the node: the very
                        // same node and troops are accepted once the army is home. Excluding the
                        // node on them would farm further and further out while every nearby farm
                        // still holds stock, so the node stays a candidate and the slot retries on
                        // a flat 25 s instead of growing a ladder. Any other code is treated as
                        // node-suspect: the node leaves the selection for a while.
                        var heroBusy = reply.ErrorCode == HeroBusyMarchErrorCode;
                        var armyBusy = reply.ErrorCode == ArmyBusyMarchErrorCode;
                        var busyArmy = heroBusy || armyBusy;
                        // 16605 (vehicle equip error) / 16620 (vehicle not open):
                        // the configured vehicle cannot be equipped by this
                        // account. That says nothing about the node — drop the
                        // vehicle for this slot and retry right away without it
                        // instead of backing off on a march that can never pass.
                        var vehicleEquip = IsVehicleEquipRejection(reply.ErrorCode, slot.VehicleId);
                        var classKey = heroBusy ? "hero_busy"
                            : armyBusy ? "army_busy"
                            : vehicleEquip ? "vehicle_equip"
                            : $"error_{reply.ErrorCode}";
                        string? detail = null;
                        lock (_farmLock)
                        {
                            // 5017: the blocking march can stay out for hours, so its
                            // retry ladders from the 2 min floor. 5043: the army is
                            // home within minutes of the node freeing, so a flat 25 s
                            // keeps the slot on the node without hammering the server.
                            if (vehicleEquip)
                                _farmVehicleDisabledSlots.Add(slot.Index);
                            var delay = _farmTargets.NoteRejectedDispatch(slot.Index, farmTarget, target,
                                classKey, nodeSuspect: !busyArmy && !vehicleEquip, DateTime.UtcNow,
                                heroBusy ? FarmTargetLedger.HeroBusyRetryFloor : null,
                                vehicleEquip ? TimeSpan.FromSeconds(2)
                                    : armyBusy ? TimeSpan.FromSeconds(25) : null);
                            var classes = _farmTargets.ServerErrorClasses(slot.Index);
                            detail = heroBusy
                                ? $"One of this slot's heroes is already leading another march; recall it or pick a different hero. Retry in {(int)delay.TotalSeconds}s."
                                : armyBusy
                                    ? "This slot's army is still inside its previous march; the same node is retried when the march is home. " +
                                      $"Retry in {(int)delay.TotalSeconds}s."
                                    : vehicleEquip
                                        ? $"The server rejected this slot's vehicle (error {reply.ErrorCode}); " +
                                          $"retrying without a vehicle in {(int)delay.TotalSeconds}s."
                                        : $"The server rejected the gathering request (error {reply.ErrorCode}); " +
                                          $"retry in {(int)delay.TotalSeconds}s.";
                            Log($"Slot {slot.Index + 1}: {detail} Rejection classes: {FormatErrorClasses(classes)}.", "warn");
                        }

                        EmitAutoFarmStatus("blocked", dispatchedSlot, target, detail,
                            errorKind: heroBusy ? "hero_busy" : armyBusy ? "army_busy" : vehicleEquip ? "vehicle_equip" : null);
                        return;
                    }

                    lock (_farmLock)
                    {
                        _farmTargets.NoteDispatchAccepted(slot.Index);
                        _farmLastIssueUtc.Remove(slot.Index);
                        _farmHumanSimDispatchAt.Remove(slot.Index);
                        farmTarget.MarchIndex = reply.MarchIndex;
                        farmTarget.MarchEntityId = reply.MarchEntityId;
                        if (reply.MarchIndex != 0)
                            _farmMarchSlots[reply.MarchIndex] = slot.Index;
                        if (reply.MarchEntityId != 0)
                            _farmMarchEntities[reply.MarchEntityId] = (slot.Index, DateTime.UtcNow);
                        var sentAt = DateTime.UtcNow;
                        // Seed the march-speed prior from the troop table's
                        // Speed (relative to the marchable median) so the
                        // first busy bound uses this stack's pace, not a
                        // fleet-wide guess; measured trips blend over it.
                        if (_farmMarchSpeed <= 0)
                        {
                            var priorSpeed = FarmCatalog.CatalogInitialSpeed(slot.TroopId, FarmDefaultMarchSpeed);
                            if (priorSpeed > 0)
                                _farmMarchSpeed = priorSpeed;
                        }
                        var gatherSeconds = EstimateFarmGatherSeconds(dispatchedSlot, target);
                        _farmMarchBusy[slot.Index] = (
                            reply.MarchEntityId, target.EntityId, target.X, target.Y, sentAt,
                            EstimateMarchBusyUntilLocked(sentAt, gatherSeconds, target.X, target.Y),
                            gatherSeconds, reply.MarchIndex);
                    }

                    EmitAutoFarmStatus("sent", dispatchedSlot, target);
                }
                catch
                {
                    lock (_farmLock)
                        _farmTargets.Remove(slot.Index);
                    throw;
                }
            }
        }

        private static string FormatErrorClasses(IReadOnlyDictionary<string, int> classes) =>
            classes.Count == 0
                ? "none"
                : string.Join(", ", classes.OrderByDescending(pair => pair.Value).Select(pair => $"{pair.Key}={pair.Value}"));

        private static bool NodeMatches(WorldEntity node, AutoFarmSlotPayload slot)
        {
            // The farm targets the nearest node of the chosen resource type
            // whatever its level (the game spawns levels 1-7; level is not part
            // of the plan), so adoption matches on the type alone.
            if (node.ResourceConfigId is not uint configId)
                return false;
            var definition = FarmCatalog.NodeByConfigId(configId);
            return definition is not null && definition.Type == slot.Resource;
        }

        private bool ShouldReportFarmIssue(int slotIndex)
        {
            lock (_farmLock)
            {
                var now = DateTime.UtcNow;
                if (_farmLastIssueUtc.TryGetValue(slotIndex, out var last) &&
                    now - last < TimeSpan.FromMinutes(1))
                    return false;
                _farmLastIssueUtc[slotIndex] = now;
                return true;
            }
        }

        private void EmitAutoFarmStatus(string status, AutoFarmSlotPayload? slot = null,
            WorldEntity? target = null, string? detail = null, bool includeFormation = true,
            string? errorKind = null)
        {
            var data = new JsonObject
            {
                ["status"] = status,
                ["slot_index"] = slot?.Index ?? -1,
                ["resource"] = slot?.Resource ?? 0,
                ["level"] = slot?.NodeLevel ?? 0,
                ["x"] = target is null ? null : JsonValue.Create(target.X),
                ["y"] = target is null ? null : JsonValue.Create(target.Y),
                ["detail"] = detail,
                ["error_kind"] = errorKind,
                ["hero1_id"] = includeFormation && slot is not null ? JsonValue.Create(slot.Hero1) : null,
                ["hero2_id"] = includeFormation && slot is not null ? JsonValue.Create(slot.Hero2) : null,
                ["vehicle_id"] = includeFormation && slot is not null ? JsonValue.Create(slot.VehicleId) : null,
                ["troop_id"] = includeFormation && slot is not null ? JsonValue.Create(slot.TroopId) : null,
                ["troop_count"] = includeFormation && slot is not null ? JsonValue.Create(slot.TroopCount) : null
            };
            _emit("farm_status", Id, data);
        }

        /// <summary>
        /// The dispatched march's own entity stopped moving: standing at the
        /// node it reached the resource (the walk-home hold is now measured
        /// exactly), and standing next to the castle it is back home — the
        /// hero is free, the walk-home pause is lifted and the slot may march
        /// again immediately.
        /// </summary>
        private void HandleEntityStopMove(byte[] body)
        {
            Protocol.EntityStopMove stop;
            try
            {
                stop = Protocol.ParseEntityStopMove(body);
            }
            catch (ProtocolError)
            {
                return;
            }

            if (stop.EntityId == 0)
                return;
            string? homeLog = null;
            AutoFarmSlotPayload? homeSlot = null;
            lock (_farmLock)
            {
                // Purge stale entries lazily, on the ledger's own march-entity
                // TTL: a long gather must not lose its home-stop recognition.
                var expired = _farmMarchEntities
                    .Where(pair => DateTime.UtcNow - pair.Value.SentAtUtc > _farmTargets.Durations.MarchEntityTtl)
                    .Select(pair => pair.Key)
                    .ToList();
                foreach (var key in expired)
                    _farmMarchEntities.Remove(key);

                var machine = _farmTargets.Targets
                    .FirstOrDefault(target => target.MarchEntityId == stop.EntityId);
                var isOurs = machine is not null || _farmMarchEntities.ContainsKey(stop.EntityId);
                if (!isOurs)
                    return;

                // Arriving at the node and arriving home are told apart by which
                // place the stop stands nearer to. A resource node right next to
                // the castle (every nearest-free node can be) must not be mistaken
                // for "back home": an outbound march that stops on it is arriving,
                // not returning. The old ±20000 castle box tested nearCastle first
                // and resolved gathering marches as returned, which freed the slot
                // to dispatch a busy army straight into error 5043.
                var where = FarmMarchGeometry.ClassifyStop(stop.X, stop.Y,
                    _farmHasCastlePosition, _farmCastleX, _farmCastleY,
                    machine is not null && machine.Target.HasPosition,
                    machine?.Target.X ?? 0, machine?.Target.Y ?? 0);
                switch (where)
                {
                    case FarmMarchStop.AtNode:
                    {
                        // The march reached its node: the exact arrival, and the
                        // walk-home measurement starts here.
                        if (machine is not null && machine.ActivatedAtUtc is null)
                        {
                            machine.MarkActivated(DateTime.UtcNow);
                            LearnFarmMarchSpeedLocked(machine, machine.Target);
                        }

                        // Re-arm the busy bound from the actual arrival: gather
                        // (catalog-rate estimate) + walk home + margin.
                        var atSlot = machine?.Slot.Index
                            ?? (_farmMarchEntities.TryGetValue(stop.EntityId, out var arrived) ? arrived.Slot : -1);
                        if (atSlot >= 0 && _farmMarchBusy.TryGetValue(atSlot, out var busyAtNode))
                        {
                            var until = EstimateMarchBusyUntilLocked(
                                DateTime.UtcNow, busyAtNode.GatherSeconds, busyAtNode.X, busyAtNode.Y);
                            if (until > busyAtNode.BusyUntilUtc)
                                _farmMarchBusy[atSlot] = (busyAtNode.MarchEntityId, busyAtNode.NodeEntityId,
                                    busyAtNode.X, busyAtNode.Y, busyAtNode.SentAtUtc, until, busyAtNode.GatherSeconds, busyAtNode.MarchIndex);
                        }
                        break;
                    }

                    case FarmMarchStop.Home:
                    {
                        // Back home: the hero is free — the walk-home hold drops and
                        // the march resolves (a recalled slot simply stays paused).
                        // The registry entry survives the machine's own resolution,
                        // which happens the moment the node frees.
                        var slotIndex = machine?.Slot.Index
                            ?? (_farmMarchEntities.TryGetValue(stop.EntityId, out var march) ? march.Slot : -1);
                        _farmMarchEntities.Remove(stop.EntityId);
                        _farmMarchBusy.Remove(slotIndex);
                        // Coming home is conclusive evidence for the slot too:
                        // its hero is free whatever earlier dispatch said.
                        if (slotIndex >= 0)
                            ClearFarmOutcomeUnknownLocked(slotIndex);
                        if (machine is not null)
                        {
                            _farmTargets.Resolve(machine.Slot.Index, returned: true, DateTime.UtcNow, EstimateFarmTravelLocked(machine));
                            ArmHumanSimWait(machine.Slot.Index, DateTime.UtcNow);
                        }
                        _farmTargets.ClearSlotCooldown(slotIndex);
                        // Deferred past the lock: _emit runs the UI subscriber
                        // synchronously and must not stall _farmLock holders.
                        homeLog = $"Auto Farm slot {slotIndex + 1}: the march is back home; the slot can march again.";
                        homeSlot = machine?.Slot;
                        _farmWake.Set();
                        break;
                    }
                }
            }

            if (homeLog is not null)
                Log(homeLog, "debug");
            if (homeSlot is not null)
                EmitAutoFarmStatus("home", homeSlot);
        }

        /// <summary>
        /// Recall the march of one slot: the game's own MoveBack command,
        /// addressed by the march slot the dispatch reply assigned. The slot is
        /// paused afterwards — the farm must not immediately send the troops
        /// out again; Resume re-arms it.
        /// </summary>
        private void RecallFarmMarch(int slotIndex)
        {
            ulong marchIndex;
            lock (_farmLock)
            {
                if (slotIndex < 0 ||
                    !_farmTargets.TryGet(slotIndex, out var machine) ||
                    machine is null ||
                    machine.MarchIndex == 0)
                {
                    return;
                }

                marchIndex = machine.MarchIndex;
                _farmRecalledSlots.Add(slotIndex);
            }

            var game = _game;
            if (game is null)
                return;
            try
            {
                SendFarmMoveBack(game, _farmRegionId, marchIndex);
                Log($"Auto Farm slot {slotIndex + 1}: the march was recalled; the slot stays paused until resumed.", "info");
                EmitAutoFarmState();
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException
                                               or SocketException or InvalidOperationException)
            {
                Log($"Auto Farm slot {slotIndex + 1}: the recall could not be sent: {exception.Message}", "warn");
            }
        }

        /// <summary>
        /// The game's own MoveBack command (<c>0x2790</c>, TargetType 3)
        /// addressed by the server-assigned march slot. Fire-and-forget: no
        /// reply is awaited and the caller never waits for the walk home.
        /// </summary>
        private static void SendFarmMoveBack(GameClient game, ulong regionId, ulong marchIndex) =>
            game.Send(Protocol.Pack(Protocol.Move, Protocol.Concat(
                Protocol.FVarint(Protocol.LayoutField("MsgCL2GSMarchCommandRequest", "MarchIndex", 1), marchIndex),
                Protocol.FMsg(Protocol.LayoutField("MsgCL2GSMarchCommandRequest", "Command", 2),
                    Protocol.FVarint(Protocol.LayoutField("MarchCommand", "TargetType", 3), 3),
                    Protocol.FVarint(Protocol.LayoutField("MarchCommand", "IsQuarter", 5), 1)),
                Protocol.FVarint(Protocol.LayoutField("MsgCL2GSMarchCommandRequest", "RegionId", 3), regionId))));

        /// <summary>
        /// Recall every out march when the farm stops: each slot's
        /// server-assigned MarchIndex (from its target machine, its busy
        /// entry or the dispatch-time mapping — whichever survived) gets a
        /// MoveBack and the slot is parked as recalled. The commands are
        /// issued back-to-back without awaiting replies or home arrivals;
        /// the troops come home on the server's schedule, and a fresh Start
        /// re-arms the slots as usual.
        /// </summary>
        private void RecallAllFarmMarchesOnStop()
        {
            List<(int SlotIndex, ulong MarchIndex)> recalls;
            ulong regionId;
            lock (_farmLock)
            {
                var bySlot = new Dictionary<int, ulong>();
                foreach (var machine in _farmTargets.Targets)
                {
                    if (machine.MarchIndex != 0)
                        bySlot[machine.Slot.Index] = machine.MarchIndex;
                }
                foreach (var (slotIndex, busy) in _farmMarchBusy)
                {
                    if (busy.MarchIndex != 0 && !bySlot.ContainsKey(slotIndex))
                        bySlot[slotIndex] = busy.MarchIndex;
                }
                foreach (var (marchIndex, slotIndex) in _farmMarchSlots)
                {
                    if (!bySlot.ContainsKey(slotIndex))
                        bySlot[slotIndex] = marchIndex;
                }

                foreach (var slotIndex in bySlot.Keys)
                    _farmRecalledSlots.Add(slotIndex);
                recalls = bySlot
                    .Select(pair => (pair.Key, pair.Value))
                    .OrderBy(pair => pair.Key)
                    .ToList();
                regionId = _farmRegionId;
            }

            if (recalls.Count == 0)
                return;

            var game = _game;
            var sent = 0;
            foreach (var (slotIndex, marchIndex) in recalls)
            {
                if (game is null || regionId == 0)
                    break;
                try
                {
                    SendFarmMoveBack(game, regionId, marchIndex);
                    sent++;
                }
                catch (Exception exception) when (exception is IOException or ObjectDisposedException
                                                   or SocketException or InvalidOperationException)
                {
                    Log($"Auto Farm slot {slotIndex + 1}: the stop-recall could not be sent: {exception.Message}", "warn");
                }
            }

            Log($"Auto Farm stopped: recall ordered for {sent} of {recalls.Count} marching slot(s); " +
                "the troops are on their way home (not waited for).", "info");
            EmitAutoFarmState();
        }

        /// <summary>Re-arm a recalled slot so the farm marches it out again.</summary>
        private void ResumeFarmSlot(int slotIndex)
        {
            lock (_farmLock)
                _farmRecalledSlots.Remove(slotIndex);
            _farmWake.Set();
            EmitAutoFarmState();
        }

        /// <summary>
        /// The one snapshot the Auto Farm panel asks for when it opens: every
        /// slot with its live state (empty / marching / gathering / returning /
        /// blocked / cooling down) and the composition of the march it holds.
        /// </summary>
        private void EmitAutoFarmState()
        {
            AutoFarmPlanPayload? plan;
            var slotData = new JsonArray();
            lock (_farmLock)
            {
                plan = _farmPlan;
                var machines = _farmTargets.Targets
                    .ToDictionary(machine => machine.Slot.Index);
                var now = DateTime.UtcNow;
                for (var index = 0; index < AutoFarmSettings.MaxSlots; index++)
                {
                    AutoFarmSlotPayload? composition;
                    string state;
                    var detail = (string?)null;
                    long? x = null, y = null;
                    var since = (string?)null;
                    if (_farmRecalledSlots.Contains(index))
                    {
                        // The recall is on its way home; the slot stays paused
                        // (no re-dispatch) until the panel resumes it.
                        composition = plan?.Slots.FirstOrDefault(slot => slot.Index == index);
                        state = "paused";
                        detail = "Recalled by the panel; the march is on its way home until resumed.";
                    }
                    else if (machines.TryGetValue(index, out var machine))
                    {
                        composition = machine.Slot;
                        state = machine.Phase switch
                        {
                            FarmTargetPhase.PendingConfirm => "marching",
                            FarmTargetPhase.Active => "gathering",
                            _ => "returning"
                        };
                        if (plan is not { Enabled: true })
                        {
                            // The farm is stopped but its march is still out;
                            // Start reconciles and re-arms the slot.
                            state = "off";
                            detail = "The farm is stopped; the march is still out.";
                        }
                        x = machine.Target.X;
                        y = machine.Target.Y;
                        since = machine.PhaseSinceUtc.ToString("O");
                    }
                    else if (IsFarmOutcomeUnknownLocked(index))
                    {
                        composition = plan?.Slots.FirstOrDefault(slot => slot.Index == index);
                        var recoveryAt = FarmOutcomeUnknownRecoveryAtLocked(index);
                        if (recoveryAt is { } at && now >= at)
                        {
                            // The quarantine window has passed; the next farm
                            // pass clears it and re-dispatches on its own.
                            state = "empty";
                            detail = "The march outcome is unknown; resuming automatically now.";
                        }
                        else
                        {
                            state = "blocked";
                            detail = $"The march outcome is unknown; this slot resumes automatically{(recoveryAt is { } retry ? $" at {retry.ToLocalTime():HH:mm:ss}" : "")} if no march sighting arrives first.";
                        }
                    }
                    else if (_farmTargets.IsCoolingDown(index, now))
                    {
                        composition = plan?.Slots.FirstOrDefault(slot => slot.Index == index);
                        state = "cooldown";
                        var retry = _farmTargets.RetryAtUtc(index);
                        detail = retry is null ? null
                            : $"The server rejected the last march; retrying at {retry.Value.ToLocalTime():HH:mm:ss}.";
                    }
                    else if (plan is { Enabled: true } &&
                             index < plan.SlotLimit &&
                             plan.Slots.Any(slot => slot.Index == index && slot.Enabled))
                    {
                        composition = plan.Slots.FirstOrDefault(slot => slot.Index == index);
                        state = "empty";
                    }
                    else
                    {
                        composition = null;
                        state = "off";
                    }

                    slotData.Add(new JsonObject
                    {
                        ["index"] = index,
                        ["state"] = state,
                        ["resource"] = composition?.Resource ?? 0,
                        ["level"] = composition?.NodeLevel ?? 0,
                        ["hero1"] = composition?.Hero1 ?? 0,
                        ["hero2"] = composition?.Hero2 ?? 0,
                        ["vehicle_id"] = composition?.VehicleId ?? 0,
                        ["troop_id"] = composition?.TroopId ?? 0,
                        ["troop_count"] = composition?.TroopCount ?? 0,
                        ["target_percent"] = composition?.TargetPercent ?? 100,
                        ["x"] = x is null ? null : JsonValue.Create(x.Value),
                        ["y"] = y is null ? null : JsonValue.Create(y.Value),
                        ["since"] = since,
                        ["detail"] = detail
                    });
                }
            }

            _emit("farm_state", Id, new JsonObject
            {
                ["enabled"] = plan is { Enabled: true },
                ["developer_mode"] = plan is { DeveloperMode: true },
                ["slots"] = slotData
            });
        }

        /// <summary>
        /// Answer a <c>farm_state</c> request with the session roster the farm
        /// panel needs (heroes with level/awaken/skin/power, troop stacks,
        /// owned special vehicles, castle level and the steel/oil research
        /// gates). The GUI reads the same state in-process; headless drivers
        /// (the CLI) otherwise cannot build a valid farm plan blindly.
        /// </summary>
        private void EmitFarmRoster()
        {
            HeroRecord[] heroes;
            TroopRecord[] troops;
            uint[] specialVehicles;
            bool specialVehiclesKnown;
            lock (_bountyLock)
            {
                heroes = _heroes.ToArray();
                troops = _troops.ToArray();
                specialVehicles = _specialVehicles.OrderBy(id => id).ToArray();
                specialVehiclesKnown = _specialVehiclesKnown;
            }

            uint castleLevel = 0;
            lock (_cityGrowthLock)
            {
                castleLevel = _citySnapshot?.Buildings
                    .FirstOrDefault(building => building.Type == CityGrowthPlanner.CastleBuildingType)?.Level ?? 0;
            }

            bool techKnown;
            uint steelTech = 0, oilTech = 0;
            lock (_growUpLock)
            {
                techKnown = _techKnown;
                steelTech = _techLevels.GetValueOrDefault(FarmScienceSteelTechId);
                oilTech = _techLevels.GetValueOrDefault(FarmScienceOilTechId);
            }

            var heroData = new JsonArray();
            foreach (var hero in heroes)
            {
                heroData.Add(new JsonObject
                {
                    ["id"] = JsonValue.Create(hero.Id),
                    ["level"] = JsonValue.Create(hero.Level),
                    ["star"] = JsonValue.Create(hero.Star),
                    ["awakened"] = hero.Awakened,
                    ["skin_id"] = JsonValue.Create(hero.SkinId),
                    ["battle_power"] = JsonValue.Create(hero.BattlePower)
                });
            }

            var troopData = new JsonArray();
            foreach (var troop in troops)
            {
                troopData.Add(new JsonObject
                {
                    ["id"] = JsonValue.Create(troop.Id),
                    ["count"] = JsonValue.Create(troop.Count)
                });
            }

            _emit("farm_roster", Id, new JsonObject
            {
                ["castle_level"] = castleLevel,
                ["heroes"] = heroData,
                ["troops"] = troopData,
                ["special_vehicles"] = new JsonArray(specialVehicles.Select(id => (JsonNode)JsonValue.Create(id)).ToArray()),
                ["special_vehicles_known"] = specialVehiclesKnown,
                ["tech_known"] = techKnown,
                ["tech_5001_steel"] = steelTech,
                ["tech_5002_oil"] = oilTech
            });
        }

        private void HandleCreateMarchReply(byte[] body)
        {
            CreateMarchResult reply;
            try
            {
                reply = Protocol.ParseCreateMarchReply(body);
            }
            catch (ProtocolError exception)
            {
                Log($"Could not decode the gathering-march reply: {exception.Message}", "warn");
                return;
            }

            _farmReplyGate.Enqueue(reply);
        }

        /// <summary>
        /// <c>MsgGS2CLMarchRemoveNotice</c> (0x2794): the server frees the
        /// march slot with this MarchIndex. That is conclusive home evidence
        /// for whichever farm slot owns the index — release its busy gate
        /// (and any unknown-outcome quarantine) immediately instead of
        /// waiting out the estimated walk-home bound, which is exactly the
        /// timer that used to keep slots parked for minutes after the army
        /// was already home (and, when it expired early, fed 5017/5043).
        /// </summary>
        private void HandleMarchRemoveNotice(byte[] body)
        {
            ulong marchIndex;
            try
            {
                marchIndex = Protocol.ParseMarchRemoveNotice(body);
            }
            catch (ProtocolError)
            {
                return;
            }

            if (marchIndex == 0)
                return;

            bool released = false;
            lock (_farmLock)
            {
                // The dispatch-time mapping survives the busy gate (the home
                // stop usually releases that first), so consult it before
                // the busy table; fall back to the busy entry for marches
                // dispatched before this session recorded a mapping.
                int? mappedSlot = null;
                if (_farmMarchSlots.TryGetValue(marchIndex, out var recordedSlot))
                {
                    mappedSlot = recordedSlot;
                    _farmMarchSlots.Remove(marchIndex);
                }
                else
                {
                    var busySlot = _farmMarchBusy
                        .FirstOrDefault(pair => pair.Value.MarchIndex == marchIndex).Key;
                    if (_farmMarchBusy.TryGetValue(busySlot, out var busy) && busy.MarchIndex == marchIndex)
                        mappedSlot = busySlot;
                }

                if (mappedSlot is { } slot)
                {
                    _farmMarchBusy.Remove(slot);
                    ClearFarmOutcomeUnknownLocked(slot);
                    // The ledger's walk-home hold is a separate gate checked
                    // before the busy gate; a server-freed slot must clear
                    // that too, or the slot stays parked on the estimate
                    // long after the army is home. A rejection backoff is
                    // deliberately left untouched.
                    if (_farmTargets.CooldownKind(slot) == FarmCooldownKind.WalkHome)
                        _farmTargets.ClearSlotCooldown(slot);
                    released = true;
                    Log($"Auto Farm slot {slot + 1}: server freed march slot {marchIndex}; the army is home.", "debug");
                }
            }

            if (released)
                _farmWake.Set();
        }

        /// <summary>
        /// <c>MsgGS2CLStartMarchTimeDataNotice</c> (0x380B): the server's own
        /// start/end times for a march entity. For a farm march this replaces
        /// the estimated busy-until bound (gather estimate + travel + 5 min
        /// margin) with the authoritative end time, and confirms the outcome
        /// of a dispatch whose create-march reply never arrived.
        /// </summary>
        private void HandleStartMarchTimeDataNotice(byte[] body)
        {
            Protocol.StartMarchTimeData data;
            try
            {
                data = Protocol.ParseStartMarchTimeDataNotice(body);
            }
            catch (ProtocolError)
            {
                return;
            }

            if (data.MarchEntityId == 0)
                return;

            var endUtc = FarmNoticeTimeToUtc(data.EndTime);
            bool known = false;
            lock (_farmLock)
            {
                var slot = _farmMarchBusy
                    .FirstOrDefault(pair => pair.Value.MarchEntityId == data.MarchEntityId).Key;
                var owned = _farmMarchBusy.TryGetValue(slot, out var busy) && busy.MarchEntityId == data.MarchEntityId;
                if (!owned && _farmMarchEntities.TryGetValue(data.MarchEntityId, out var tracked))
                {
                    slot = tracked.Slot;
                    owned = true;
                }

                if (owned)
                {
                    known = true;
                    ClearFarmOutcomeUnknownLocked(slot);
                    if (endUtc is { } pastEnd && pastEnd <= DateTime.UtcNow
                        && _farmMarchBusy.ContainsKey(slot))
                    {
                        // The server's own end time has already passed: this
                        // march is home whatever the estimates believed.
                        _farmMarchBusy.Remove(slot);
                        if (_farmTargets.CooldownKind(slot) == FarmCooldownKind.WalkHome)
                            _farmTargets.ClearSlotCooldown(slot);
                        Log($"Auto Farm slot {slot + 1}: server march end time already passed; the army is home.", "debug");
                    }
                    else if (endUtc is { } end && _farmMarchBusy.TryGetValue(slot, out var current)
                        && end > DateTime.UtcNow && end < DateTime.UtcNow.AddHours(48)
                        && end != current.BusyUntilUtc)
                    {
                        _farmMarchBusy[slot] = (current.MarchEntityId, current.NodeEntityId, current.X, current.Y,
                            current.SentAtUtc, end, current.GatherSeconds, current.MarchIndex);
                        Log($"Auto Farm slot {slot + 1}: server march end time {end.ToLocalTime():HH:mm:ss} now bounds the busy gate.", "debug");
                    }
                }
            }

            if (known)
                _farmWake.Set();
        }

        /// <summary>Convert a server notice timestamp (unix seconds, or ms when it looks like ms) to UTC; null when implausible.</summary>
        private static DateTime? FarmNoticeTimeToUtc(ulong value)
        {
            try
            {
                if (value is >= 1_000_000_000_000UL and < 4_102_444_800_000UL) // milliseconds
                    return DateTimeOffset.FromUnixTimeMilliseconds((long)value).UtcDateTime;
                if (value is >= 1_000_000_000UL and < 4_102_444_800UL) // seconds
                    return DateTimeOffset.FromUnixTimeSeconds((long)value).UtcDateTime;
            }
            catch (ArgumentOutOfRangeException)
            {
            }

            return null;
        }

        private void EmitTransportFailure(string reason, ulong targetId, string message)
        {
            _emit("transport_result", Id, new JsonObject
            {
                ["success"] = false,
                ["reason"] = reason,
                ["error_code"] = -1,
                ["message"] = message,
                ["target_id"] = JsonValue.Create(targetId)
            });
            Log(message, "warn");
        }

        private void HandleTransportCapacityReply(byte[] body)
        {
            CarriageCapacityReply reply;
            try
            {
                reply = Protocol.ParseCarriageCapacityReply(body);
            }
            catch (ProtocolError exception)
            {
                Log($"Could not decode the Trading Post limits: {exception.Message}", "warn");
                return;
            }

            var entries = new JsonArray();
            foreach (var entry in reply.Entries)
            {
                var row = TradingPostLevels.Find(entry.TradingPostLevel);
                entries.Add(new JsonObject
                {
                    ["player_id"] = JsonValue.Create(entry.PlayerId),
                    ["level"] = entry.TradingPostLevel,
                    ["sent_today"] = JsonValue.Create(entry.SentToday),
                    ["received_today"] = JsonValue.Create(entry.ReceivedToday),
                    ["per_send"] = JsonValue.Create(row?.TradingLoad ?? 0),
                    ["daily_supply"] = JsonValue.Create(row?.DeliveryLoad ?? 0),
                    ["daily_receive"] = JsonValue.Create(row?.ReceivingLoad ?? 0),
                    ["tax_permille"] = row?.TradingTax ?? 0
                });
            }

            ulong selfId = 0;
            lock (_playerLock)
            {
                if (_playerBase is { } player)
                    selfId = player.PlayerId;
            }

            _emit("transport_capacity", Id, new JsonObject
            {
                ["error_code"] = reply.ErrorCode,
                ["self_id"] = JsonValue.Create(selfId),
                ["target_id"] = JsonValue.Create(_capacityQueryTarget),
                ["entries"] = entries
            });
        }

        private void HandleTransportCreateReply(byte[] body)
        {
            CarriageCreateResult result;
            try
            {
                result = Protocol.ParseCreateCarriageReply(body);
            }
            catch (ProtocolError exception)
            {
                Log($"Could not decode the transport reply: {exception.Message}", "warn");
                return;
            }

            ulong target;
            uint subType;
            ulong requested;
            lock (_carriageLock)
            {
                // Replies arrive in send order on this connection, so the head
                // of the queue is this reply's transport even when a second
                // send raced ahead of the first reply.
                (target, subType, requested, _) = _carriagePending.Count > 0
                    ? _carriagePending.Dequeue()
                    : (0UL, 0u, 0UL, 0UL);
            }

            var targetName = string.Empty;
            lock (_transportLock)
            {
                if (_castles.TryGetValue(target, out var castle))
                    targetName = castle.PlayerName;
            }

            var amount = result.Success && result.Value > 0 ? result.Value : requested;
            _emit("transport_result", Id, new JsonObject
            {
                ["success"] = result.Success,
                ["error_code"] = result.ErrorCode,
                ["amount"] = JsonValue.Create(amount),
                ["sub_type"] = subType,
                ["target_id"] = JsonValue.Create(target),
                ["target_name"] = targetName,
                ["tax_permille"] = result.Tax,
                ["march_entity"] = JsonValue.Create(result.EntityId)
            });

            if (result.Success)
            {
                Log($"Transport accepted: {amount:N0} to {(targetName.Length == 0 ? "the receiver" : targetName)}" +
                    (result.Tax > 0 ? $" (tax {result.Tax / 10.0:0.#}%)." : "."));
                // The resources left the city when the server took the truck:
                // take them off the shown numbers now instead of waiting for a
                // base notice that never comes.
                ChangeCityResources(subType,
                    -(long)Math.Min(amount, (ulong)long.MaxValue));
            }
            else
            {
                Log($"The game server refused the transport (error {result.ErrorCode}).", "warn");
            }
        }

        // ---- Bounty turntable (the wheel) -----------------------------------

        /// <summary>
        /// The wheel spends Bounty Tickets, 100 per spin, at most 5 spins in one
        /// request. While it is on it keeps spending until the balance can no
        /// longer pay a single spin; then it stops itself and the button of the
        /// card goes back to its normal colour.
        /// </summary>
        private void SetAutoSpin(bool? enabled)
        {
            if (enabled is null)
                throw new ArgumentException("Bounty wheel enabled must be a boolean.");

            if (!enabled.Value)
            {
                _autoSpin = false;
                CancelSpinPending();
                _spinWorkerStop = true;
                EmitSpinState("off", false);
                Log("Bounty wheel stopped.");
                return;
            }

            if (_game is null)
                throw new ArgumentException("Connect this account before spinning the Bounty wheel.");

            _autoSpin = true;
            EnsureSpinWorker();
            EmitSpinState("spinning");
            Log($"Bounty wheel on: each spin spends {Protocol.BountySpinCost:N0} Bounty Tickets, " +
                $"up to {Protocol.BountyMaxSpinsPerRequest} spins per turn.");
        }

        private void EmitSpinState(string state, bool? enabled = null, int errorCode = 0, uint spent = 0)
        {
            _spinStateName = state;
            _emit("bounty_spin", Id, new JsonObject
            {
                ["enabled"] = enabled ?? _autoSpin,
                ["state"] = state,
                ["error_code"] = errorCode,
                ["spent"] = JsonValue.Create(spent),
                ["activity_id"] = JsonValue.Create(_turntableActivityId)
            });
        }

        /// <summary>
        /// Cancel the in-flight wheel draw (if any) so its 20 s wait ends now
        /// instead of timing out later and stopping a re-enabled wheel.
        /// </summary>
        private void CancelSpinPending()
        {
            TaskCompletionSource<BountyTurntableReply>? pending;
            lock (_spinLock)
            {
                pending = _spinPending;
                _spinPending = null;
            }

            pending?.TrySetCanceled();
        }

        private void EnsureSpinWorker()
        {
            if (_shutdown)
            {
                _spinWorkerStop = true;
                return;
            }

            // Clear the stop flag BEFORE the alive check: a worker sleeping
            // between ticks is alive but about to exit on the old stop flag;
            // clearing it first lets that same worker carry on.
            _spinWorkerStop = false;
            if (_spinWorker is { IsAlive: true })
                return;
            _spinWorker = new Thread(SpinLoop) { IsBackground = true, Name = $"spin-{Id}" };
            _spinWorker.Start();
        }

        private void SpinLoop()
        {
            while (!_spinWorkerStop)
            {
                try
                {
                    SpinTick();
                }
                catch (Exception exception)
                {
                    // A bad tick must never kill the account thread.
                    Log($"Bounty wheel tick failed: {exception.Message}", "warn");
                }

                Thread.Sleep(400);
            }
        }

        private void SpinTick()
        {
            if (!_autoSpin)
                return;
            var game = _game;
            if (game is null)
                return;

            ulong tickets;
            bool known;
            ulong seqBefore;
            lock (_itemLock)
            {
                tickets = _bountyTickets;
                known = _bountyTicketKnown;
                seqBefore = _ticketSeq;
            }

            if (!known)
            {
                // The item list that carries the balance has not arrived yet.
                if (_spinStateName != "waiting")
                    EmitSpinState("waiting");
                return;
            }

            if (tickets < Protocol.BountySpinCost)
            {
                _autoSpin = false;
                EmitSpinState("insufficient", false);
                Log($"Bounty wheel stopped: {tickets:N0} Bounty Ticket(s) left, but one spin costs " +
                    $"{Protocol.BountySpinCost:N0}. Bounty Tickets are not enough to spin.", "error");
                return;
            }

            var spins = SpinsForBalance(tickets);

            TaskCompletionSource<BountyTurntableReply> pending;
            lock (_spinLock)
            {
                if (_spinPending is not null)
                    return; // a draw is already in flight
                pending = new TaskCompletionSource<BountyTurntableReply>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                _spinPending = pending;
            }

            try
            {
                game.Send(Protocol.BuildChickenTurntableRequest(_turntableActivityId, spins));
                EmitSpinState("spinning");
                Log($"Bounty wheel: spinning {spins} time(s) for " +
                    $"{spins * Protocol.BountySpinCost:N0} Bounty Tickets.");
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException
                                               or SocketException)
            {
                lock (_spinLock)
                {
                    _spinPending = null;
                }

                _autoSpin = false;
                EmitSpinState("error", false);
                Log($"Bounty wheel stopped: {exception.Message}", "error");
                return;
            }

            BountyTurntableReply reply;
            try
            {
                if (!pending.Task.Wait(TimeSpan.FromSeconds(20)))
                    throw new TimeoutException("Timed out waiting for the Bounty wheel reply.");
                reply = pending.Task.Result;
            }
            catch (Exception) when (pending.Task.IsCanceled)
            {
                // Disabled/disconnected while drawing: not an error, and it
                // must not stop a wheel the user has since re-enabled.
                return;
            }
            catch (Exception exception)
            {
                lock (_spinLock)
                {
                    _spinPending = null;
                }

                _autoSpin = false;
                EmitSpinState("error", false);
                Log($"Bounty wheel stopped: {exception.Message}", "error");
                return;
            }

            lock (_spinLock)
            {
                _spinPending = null;
            }

            if (reply.ErrorCode != 0)
            {
                _autoSpin = false;
                EmitSpinState("error", false, reply.ErrorCode);
                Log($"Bounty wheel stopped: the game server rejected the spin " +
                    $"(error {reply.ErrorCode}).", "error");
                return;
            }

            var drawn = reply.Count > 0 ? reply.Count : spins;
            var rewards = reply.Rewards.Count > 0
                ? string.Join(", ", reply.Rewards.Select(reward => reward.Describe()))
                : $"{reply.RewardIds.Count} reward(s)";
            Log($"Bounty wheel: {drawn} spin(s) done; rewards {rewards}.");

            // The server spends the tickets itself and publishes the new balance
            // as an item update. When that update already arrived, the balance is
            // exact and booking the cost here would take it off twice (168, one
            // spin: 68 from the server, then 68 - 100 clamped to 0). Only a turn
            // whose update has not arrived is booked locally, and always for the
            // spins that were requested: reply.Count is the wheel's own count,
            // not how many spins were paid for.
            ulong seqAfter;
            ulong balance;
            lock (_itemLock)
            {
                seqAfter = _ticketSeq;
                balance = _bountyTickets;
            }

            if (seqAfter == seqBefore)
                SpendBountyTickets((ulong)spins * Protocol.BountySpinCost);
            else
                Log($"Bounty Tickets after the spin: {balance:N0} (reported by the server).");

            // Human-like pacing between turns instead of hammering the server.
            Thread.Sleep(700);
        }

        /// <summary>
        /// How many spins one turn asks for: one per 100 Bounty Tickets, never
        /// more than the 5 the game accepts in a single request. The caller has
        /// already checked that the balance pays at least one spin.
        /// </summary>
        internal static uint SpinsForBalance(ulong tickets) =>
            (uint)Math.Min(tickets / Protocol.BountySpinCost, Protocol.BountyMaxSpinsPerRequest);

        /// <summary>Spend Bounty Tickets and publish the new balance at once.</summary>
        private void SpendBountyTickets(ulong amount)
        {
            lock (_itemLock)
            {
                _bountyTickets = _bountyTickets > amount ? _bountyTickets - amount : 0;
                _bountyTicketLastReward = 0;
                _bountyTicketKnown = true;
            }

            EmitBountyTickets("spend");
        }

        private void HandleChickenTurntableNotice(byte[] body)
        {
            BountyTurntableInfo info;
            try
            {
                info = Protocol.ParseChickenTurntableNotice(body);
            }
            catch (ProtocolError exception)
            {
                Log($"Could not decode the Bounty wheel state: {exception.Message}", "warn");
                return;
            }

            if (info.ActivityId == 0)
                return;

            _turntableActivityId = info.ActivityId;
            if (!_turntableActivityFromServer)
            {
                _turntableActivityFromServer = true;
                Log($"Bounty wheel activity id from the server: {info.ActivityId}.");
            }

            _emit("bounty_turntable", Id, new JsonObject
            {
                ["activity_id"] = JsonValue.Create(info.ActivityId),
                ["refresh_count"] = JsonValue.Create(info.RefreshCount)
            });
        }

        private void HandleChickenTurntableReply(byte[] body)
        {
            BountyTurntableReply reply;
            try
            {
                reply = Protocol.ParseChickenTurntableReply(body);
            }
            catch (ProtocolError exception)
            {
                Log($"Could not decode the Bounty wheel reply: {exception.Message}", "warn");
                return;
            }

            TaskCompletionSource<BountyTurntableReply>? pending;
            lock (_spinLock)
            {
                pending = _spinPending;
                _spinPending = null;
            }

            pending?.TrySetResult(reply);
        }

        // ---- alliance auto help --------------------------------------------

        private void EmitHelpState(string state, bool? enabled = null, int pendingCount = 0, int errorCode = 0)
        {
            bool currentEnabled;
            ulong totalHelps;
            string currentMode;
            lock (_helpLock)
            {
                currentEnabled = _helpEnabled;
                totalHelps = _totalHelps;
                currentMode = _helpMode;
            }

            _emit("alliance_help_state", Id, new JsonObject
            {
                ["enabled"] = enabled ?? currentEnabled,
                ["state"] = state,
                ["mode"] = currentMode,
                ["pending_count"] = pendingCount,
                ["total_helps"] = JsonValue.Create(totalHelps),
                ["error_code"] = errorCode
            });
        }

        private void DisableAllianceAutoHelp(string state = "off")
        {
            lock (_helpLock)
            {
                _helpEnabled = false;
                _helpRetryAt = 0.0;
                _helpRetryCount = 0;
            }

            EmitHelpState(state, false);
        }

        /// <summary>Switches the Auto Help pacing the UI speed picker picked.</summary>
        private void SetAllianceHelpMode(string? mode)
        {
            if (string.IsNullOrWhiteSpace(mode))
                throw new ArgumentException(
                    "Alliance Auto Help mode must be \"human\", \"fast\", \"instant\" or \"disabled\".");
            mode = mode.Trim().ToLowerInvariant();
            if (mode is not (AllianceHelpModeHuman or AllianceHelpModeFast or
                AllianceHelpModeInstant or AllianceHelpModeDisabled))
                throw new ArgumentException(
                    "Alliance Auto Help mode must be \"human\", \"fast\", \"instant\" or \"disabled\".");

            lock (_helpLock)
            {
                _helpMode = mode;
                // Apply the new pacing right away instead of waiting out the
                // delay the previous mode put on the timers.
                _lastListRequest = 0.0;
                _lastHelpRequest = 0.0;
                if (mode == AllianceHelpModeDisabled)
                {
                    _helpEnabled = false;
                    _helpRetryAt = 0.0;
                    _helpRetryCount = 0;
                }
            }

            Log(mode == AllianceHelpModeDisabled
                ? "Alliance Auto Help disabled."
                : $"Alliance Auto Help speed set to {DescribeHelpMode(mode)}.");
            EmitHelpState(mode != AllianceHelpModeDisabled && IsHelpEnabled() ? "waiting" : "off");
        }

        /// <summary>The pace between assistance-list refreshes; call under <see cref="_helpLock"/>.</summary>
        private double HelpListIntervalSeconds()
        {
            return _helpMode switch
            {
                AllianceHelpModeFast => RandomHelpDelay(),
                AllianceHelpModeInstant => 0.0,
                _ => AllianceListRequestInterval
            };
        }

        /// <summary>The pace between help sends; call under <see cref="_helpLock"/>.</summary>
        private double HelpCooldownSeconds()
        {
            return _helpMode switch
            {
                AllianceHelpModeFast => RandomHelpDelay(),
                AllianceHelpModeInstant => 0.0,
                _ => AllianceHelpCooldown
            };
        }

        private static double RandomHelpDelay() =>
            AllianceHelpFastMinDelay +
            Random.Shared.NextDouble() * (AllianceHelpFastMaxDelay - AllianceHelpFastMinDelay);

        private static string DescribeHelpMode(string mode) => mode switch
        {
            AllianceHelpModeFast => "fast (random 100-500 ms delay)",
            AllianceHelpModeInstant => "instant (no delay)",
            AllianceHelpModeDisabled => "disabled",
            _ => "human-like (2 s list refresh, 5 s help cooldown)"
        };

        /// <summary>Schedule the next assist-list refresh after a rejection/error/cooldown, with exponential backoff. Call under _helpLock-free context; locks internally.</summary>
        private void ScheduleHelpRetry()
        {
            lock (_helpLock)
            {
                var step = _helpMode switch
                {
                    AllianceHelpModeInstant => 0.0,
                    AllianceHelpModeFast => RandomHelpDelay(),
                    _ => 5.0
                };
                var delay = step == 0.0
                    ? 0.0
                    : Math.Min(60.0, step * (1 << Math.Min(_helpRetryCount, 4)));
                _helpRetryCount++;
                _helpRetryAt = Monotonic.Now + delay;
            }
        }

        private void ResetHelpRetry()
        {
            lock (_helpLock)
            {
                _helpRetryCount = 0;
                _helpRetryAt = 0.0;
            }
        }

        /// <summary>Called from the reader's idle loop: fire a scheduled retry when due.</summary>
        private void PollHelpRetry()
        {
            bool due;
            lock (_helpLock)
            {
                due = _helpEnabled && _helpRetryAt > 0 && Monotonic.Now >= _helpRetryAt;
                if (due)
                    _helpRetryAt = 0.0;
            }

            if (due)
                RequestAllianceAssistList(force: true);
        }

        private bool RequestAllianceAssistList(bool force = false)
        {
            var guild = GetGuildState();
            if (guild.Known && !guild.InGuild)
            {
                EmitHelpState("no_guild", true);
                return false;
            }

            GameClient? game;
            lock (_helpLock)
            {
                if (!_helpEnabled)
                    return false;
                var now = Monotonic.Now;
                if (!force && now - _lastListRequest < HelpListIntervalSeconds())
                    return false;
                game = _game;
                if (game is null)
                    return false;
                _lastListRequest = now;
            }

            try
            {
                game.Send(Protocol.BuildGuildAssistListRequest());
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or SocketException)
            {
                Log($"Alliance Auto Help list request failed: {exception.Message}", "error");
                DisableAllianceAutoHelp("error");
                return false;
            }

            return true;
        }

        private void SetAllianceAutoHelp(bool? enabled)
        {
            if (enabled is null)
                throw new ArgumentException("Alliance Auto Help enabled must be a boolean.");
            if (!enabled.Value)
            {
                DisableAllianceAutoHelp();
                Log("Alliance Auto Help stopped.");
                return;
            }

            lock (_helpLock)
            {
                if (_helpMode == AllianceHelpModeDisabled)
                    throw new ArgumentException(
                        "Alliance Auto Help is disabled; choose a speed mode before enabling it.");
                if (_game is null)
                    throw new ArgumentException("Connect this account before starting Alliance Auto Help.");
                _helpEnabled = true;
                _lastListRequest = 0.0;
                _lastHelpRequest = 0.0;
            }

            var guild = GetGuildState();
            if (guild.Known && !guild.InGuild)
            {
                EmitHelpState("no_guild", true);
                Log("Alliance Auto Help is on; this account is not in an Alliance yet. " +
                    "It will start helping as soon as the server confirms a join.", "warn");
                return;
            }

            EmitHelpState("waiting", true);
            if (!guild.Known)
                RequestGuildState(force: true);
            if (!RequestAllianceAssistList(true))
            {
                // A guildless account is a waiting state, not a failure: joining
                // the Alliance later must resume help without a reconnect.
                if (IsHelpEnabled())
                    EmitHelpState("waiting", true);
                return;
            }

            Log("Alliance Auto Help started; monitoring this account's alliance.");
        }

        private void HandleAllianceAssistFrame(ushort opcode, byte[] body)
        {
            bool enabled;
            lock (_helpLock)
            {
                enabled = _helpEnabled;
            }

            if (!enabled)
                return;

            if (opcode == Protocol.GuildAssistHelpOtherReply)
            {
                GuildAssistHelpReply result;
                try
                {
                    result = Protocol.ParseGuildAssistHelpOtherReply(body);
                }
                catch (ProtocolError exception)
                {
                    Log($"Could not decode Alliance Auto Help reply: {exception.Message}", "warn");
                    return;
                }

                var errorCode = result.ErrorCode;
                var assistCount = result.AssistCount;
                if (errorCode != 0)
                {
                    Log($"Game server rejected Alliance Auto Help (error {errorCode}).", "warn");
                    EmitHelpState("help_rejected", true, 0, (int)errorCode);
                    ScheduleHelpRetry();
                }
                else
                {
                    ResetHelpRetry();
                    lock (_helpLock)
                    {
                        _totalHelps += assistCount;
                    }

                    EmitHelpState("help_confirmed", true, (int)assistCount);
                    Log($"Game server accepted Alliance Auto Help for {assistCount} assist(s) " +
                        $"(contribution {result.Contribution}).");
                    RequestAllianceAssistList();
                }

                return;
            }

            if (opcode == Protocol.GuildAssistUpdateNotice)
            {
                RequestAllianceAssistList();
                return;
            }

            if (opcode == Protocol.GuildAssistListReply)
            {
                GuildAssistListReply result;
                try
                {
                    result = Protocol.ParseGuildAssistListReply(body);
                }
                catch (ProtocolError exception)
                {
                    Log($"Could not decode alliance assistance list: {exception.Message}", "warn");
                    return;
                }

                if (result.ErrorCode != 0)
                {
                    if (result.ErrorCode == Protocol.GuildNotJoinedError)
                    {
                        // The account left its Alliance (or has not joined one
                        // yet). Keep Auto Help enabled and paused; the join
                        // notice will resume it without restarting the client.
                        SetGuildState(new GuildState { Known = true, ErrorCode = (int)result.ErrorCode },
                            "assist list");
                        EmitHelpState("no_guild", true);
                        return;
                    }

                    Log($"Alliance assistance list returned error {result.ErrorCode}.", "warn");
                    // A transient list error must not permanently disable Auto
                    // Help: stay enabled and retry with backoff.
                    EmitHelpState("error", true);
                    ScheduleHelpRetry();
                    return;
                }

                var pendingCount = result.PendingCount;
                foreach (var detail in result.Details)
                    Log($"Alliance assist record: {detail.Describe()}");
                Log($"Alliance assistance list: {result.DetailsCount} request record(s), " +
                    $"{pendingCount} eligible request record(s).");
                if (pendingCount <= 0)
                {
                    EmitHelpState("no_pending", true);
                    if (result.DetailsCount == 0)
                        Log("The game returned no active assistance request records.");
                    return;
                }

                GameClient? game;
                lock (_helpLock)
                {
                    if (!_helpEnabled)
                        return;
                    if (Monotonic.Now - _lastHelpRequest < HelpCooldownSeconds())
                    {
                        // Cooldown-discarded lists used to be dropped until the
                        // next notice; retry exactly when the cooldown ends.
                        _helpRetryAt = _lastHelpRequest + HelpCooldownSeconds();
                        return;
                    }

                    game = _game;
                    if (game is null)
                        return;
                    _lastHelpRequest = Monotonic.Now;
                }

                try
                {
                    game.Send(Protocol.BuildGuildAssistHelpOther());
                }
                catch (Exception exception) when (exception is IOException or ObjectDisposedException or SocketException)
                {
                    Log($"Alliance Auto Help request failed: {exception.Message}", "error");
                    DisableAllianceAutoHelp("error");
                    return;
                }

                EmitHelpState("help_sent", true, pendingCount);
                Log($"Sent an Alliance Auto Help request for {pendingCount} pending assist(s).");
            }
        }

        // ---- Bounty (Battle Royale) auto start -----------------------------

        private void SetBountyAuto(bool? enabled)
        {
            if (enabled is null)
                throw new ArgumentException("Bounty auto start enabled must be a boolean.");

            if (enabled.Value && _bountyUnavailable)
            {
                // Error 14000 already told us this account cannot enter the mode.
                // Keep it out instead of retrying: the other accounts continue.
                _bountyAuto = false;
                EmitBountyState("unavailable", Protocol.EatChickenUnknownError);
                Log("Bounty stays OFF for this account (error 14000 on registration); " +
                    "the other accounts keep starting matches.", "warn");
                return;
            }

            if (enabled.Value)
            {
                // Auto Bounty and Auto Farm cannot run together: they drive
                // the account around two different maps and would fight over
                // the same heroes, troops and view state. Turning Bounty on
                // stops the farm first (recalling its marches home), so the
                // armies are released to Bounty instead of being claimed by
                // both. The reverse switch lives in SetAutoFarmPlan.
                StopAutoFarmForBounty();
            }

            _bountyAuto = enabled.Value;
            if (!enabled.Value)
            {
                SetBountyPhase(BountyPhase.Off, 0, "off");
                Log("Bounty auto start stopped. A match already in progress is left untouched.");
                return;
            }

            lock (_bountyLock)
            {
                _bountyPhase = BountyPhase.NeedInfo;
                _bountyNextAction = 0;
                _bountyFailures = 0;
                _bountyError = 0;
                _bountyArmy = null; // re-pick the formation on a fresh enable
                _bountyStateName = "scanning";
            }

            if (_game is null)
            {
                EmitBountyState("waiting_for_connection");
                Log("Bounty auto start is on; connect the account to start matches.", "warn");
                return;
            }

            EnsureBountyWorker();
            EmitBountyState("scanning");
            Log("Bounty auto start enabled; scanning this account's Battle Royale state.");
        }

        /// <summary>
        /// Stop a running Auto Farm on Bounty's behalf (the two features use
        /// different maps and must never run at once) by re-entering the
        /// normal plan-stop path with the current plan disabled: the worker
        /// stops, every out march is recalled fire-and-forget, and the
        /// stopped status reaches the panel. No-op when the farm is not running.
        /// </summary>
        private void StopAutoFarmForBounty()
        {
            AutoFarmPlanPayload? current;
            lock (_farmLock)
                current = _farmPlan;
            if (current is not { Enabled: true })
                return;

            var stopped = new AutoFarmPlanPayload
            {
                Enabled = false,
                SlotLimit = current.SlotLimit,
                CastleLevel = current.CastleLevel,
                HumanSimulate = current.HumanSimulate,
                DeveloperMode = current.DeveloperMode,
                AutoDisconnectNextFarm = false,
                Slots = current.Slots
            };
            SetAutoFarmPlan(JsonSerializer.SerializeToElement(stopped));
            Log("Auto Farm stopped because Auto Bounty was turned on (the two use different maps); " +
                "its marches were recalled so the troops serve Bounty instead.", "warn");
        }

        private void EnsureBountyWorker()
        {
            _bountyWorkerStop = false;
            if (_bountyWorker is { IsAlive: true })
                return;
            _bountyWorker = new Thread(BountyLoop) { IsBackground = true, Name = $"bounty-{Id}" };
            _bountyWorker.Start();
        }

        private void BountyLoop()
        {
            while (!_bountyWorkerStop)
            {
                try
                {
                    BountyTick();
                }
                catch (Exception exception)
                {
                    // A bad tick must never kill the account thread.
                    Log($"Bounty auto start tick failed: {exception.Message}", "warn");
                }

                Thread.Sleep(750);
            }
        }

        private void BountyTick()
        {
            if (!_bountyAuto)
                return;
            var game = _game;
            if (game is null)
                return;

            BountyPhase phase;
            double nextAction;
            lock (_bountyLock)
            {
                phase = _bountyPhase;
                nextAction = _bountyNextAction;
            }

            if (Monotonic.Now < nextAction)
                return;

            switch (phase)
            {
                case BountyPhase.Off:
                case BountyPhase.NeedInfo:
                case BountyPhase.Pairing:
                case BountyPhase.InBattle:
                    SendBountyInfo(game);
                    break;
                case BountyPhase.Ended:
                case BountyPhase.Failed:
                    // The backoff expired; ask again and accept the answer.
                    SetBountyPhase(BountyPhase.NeedInfo, Monotonic.Now + 5.0, "scanning");
                    SendBountyInfo(game);
                    break;
                case BountyPhase.Ready:
                {
                    var army = GetBountyArmy();
                    if (army is null)
                        SendBountyInfo(game);
                    else
                        SendBountyRegister(game, army);
                    break;
                }
                case BountyPhase.Registering:
                    // No reply within the window: ask again instead of hanging.
                    SetBountyPhase(BountyPhase.NeedInfo, Monotonic.Now + 15, "scanning");
                    break;
                case BountyPhase.Maintenance:
                    lock (_bountyLock)
                    {
                        _bountyNextAction = Monotonic.Now + 30;
                    }
                    break;
            }
        }

        private void SendBountyInfo(GameClient game)
        {
            try
            {
                game.Send(Protocol.BuildEatChickenPairingInfoRequest());
                lock (_bountyLock)
                {
                    _bountyNextAction = Monotonic.Now + 5.0;
                }
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or SocketException)
            {
                // The reader thread reports the disconnect.
            }
        }

        private void SendBountyRegister(GameClient game, EatChickenArmy army)
        {
            try
            {
                game.Send(Protocol.BuildEatChickenPairingRegister(army));
                SetBountyPhase(BountyPhase.Registering, Monotonic.Now + 15.0, "starting");
                Log($"Starting Bounty with 1 troop (type {army.TroopId}) and 1 hero " +
                    $"(hero {army.HeroId}).");
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or SocketException)
            {
                Log($"Bounty registration could not be sent: {exception.Message}", "warn");
            }
        }

        private EatChickenArmy? GetBountyArmy()
        {
            lock (_bountyLock)
            {
                if (_bountyArmy is not null)
                    return _bountyArmy;

                var saved = _bountySavedArmy;
                if (saved is { HeroId: > 0, TroopId: > 0 })
                {
                    _bountyArmy = new EatChickenArmy
                    {
                        HeroId = saved.HeroId,
                        HeroLevel = saved.HeroLevel,
                        HeroAwakened = saved.HeroAwakened,
                        TroopId = saved.TroopId,
                        TroopCount = 1
                    };
                    return _bountyArmy;
                }

                var hero = _heroes
                    .OrderByDescending(item => item.Level)
                    .ThenByDescending(item => item.Awakened)
                    .FirstOrDefault();
                var troop = _troops
                    .Where(item => item.Count >= 1)
                    .OrderBy(item => item.Count)
                    .FirstOrDefault();
                if (hero is null || troop is null)
                    return null;

                _bountyArmy = new EatChickenArmy
                {
                    HeroId = hero.Id,
                    HeroLevel = hero.Level,
                    HeroAwakened = hero.Awakened,
                    TroopId = troop.Id,
                    TroopCount = 1
                };
                return _bountyArmy;
            }
        }

        private void SetBountyPhase(BountyPhase phase, double nextAction, string stateName,
            string? message = null, string level = "info")
        {
            bool changed;
            lock (_bountyLock)
            {
                changed = _bountyStateName != stateName;
                _bountyPhase = phase;
                _bountyNextAction = nextAction;
                _bountyStateName = stateName;
            }

            if (!changed)
                return;
            EmitBountyState(stateName);
            if (!string.IsNullOrEmpty(message))
                Log(message, level);
        }

        private string _bountyStateName = "off";

        private void EmitBountyState(string state, int errorCode = 0)
        {
            ulong region;
            lock (_bountyLock)
            {
                region = _bountyRegionId;
            }

            if (errorCode == 0 && state is "error" or "unavailable")
            {
                lock (_bountyLock)
                {
                    errorCode = _bountyError;
                }
            }

            _emit("bounty_state", Id, new JsonObject
            {
                ["enabled"] = _bountyAuto,
                ["state"] = state,
                ["region_id"] = region == 0 ? null : JsonValue.Create(region),
                ["error_code"] = errorCode
            });
        }

        private void HandleBountyPairingInfo(byte[] body)
        {
            // A poll sent before the registration may answer late. Ignore it
            // while the registration reply is still pending, otherwise it
            // could start a second matchmaking request.
            lock (_bountyLock)
            {
                if (_bountyPhase is BountyPhase.Registering or BountyPhase.Failed
                    or BountyPhase.Maintenance or BountyPhase.Ended)
                    return;
            }

            EatChickenPairingInfo info;
            try
            {
                info = Protocol.ParseEatChickenPairingInfoReply(body);
            }
            catch (ProtocolError exception)
            {
                Log($"Could not decode the Battle Royale pairing state: {exception.Message}", "warn");
                return;
            }

            if (info.ErrorCode != 0)
            {
                if (info.ErrorCode == Protocol.EatChickenUnknownError)
                {
                    // 14000 from the pairing-info poll means the same as from
                    // registration: below the mode's requirement. Lock the
                    // account off instead of rescanning every 30 s forever.
                    _bountyUnavailable = true;
                    _bountyAuto = false;
                    lock (_bountyLock)
                    {
                        _bountyError = Protocol.EatChickenUnknownError;
                    }

                    SetBountyPhase(BountyPhase.Off, 0, "unavailable",
                        "Bounty OFF for this account: the game reports error 14000 (below the Battle Royale " +
                        "power requirement, or no usable hero/troop). This account will not retry; " +
                        "the other accounts keep starting matches.", "error");
                    return;
                }

                SetBountyPhase(BountyPhase.NeedInfo, Monotonic.Now + 30, "scanning");
                Log($"Battle Royale pairing state returned error {info.ErrorCode}.", "warn");
                return;
            }

            if (info.Army is { HeroId: > 0, TroopId: > 0 } saved)
            {
                lock (_bountyLock)
                {
                    _bountySavedArmy = saved;
                    _bountyArmy = null;
                }
            }

            switch (info.Status)
            {
                case 1: // NotPairing
                    lock (_bountyLock)
                    {
                        _bountyRegionId = 0;
                    }

                    SetBountyPhase(BountyPhase.Ready, Monotonic.Now + RandomDelay(4, 9), "ready",
                        "Bounty state: not in a match; preparing the one-troop start.");
                    break;
                case 2: // InPairing
                    lock (_bountyLock)
                    {
                        _bountyRegionId = 0;
                    }

                    SetBountyPhase(BountyPhase.Pairing, Monotonic.Now + 15.0, "pairing",
                        "Bounty state: already in the matchmaking queue.");
                    break;
                case 3: // InBattle
                    SetBountyPhase(BountyPhase.InBattle, Monotonic.Now + RandomDelay(25, 40), "in_battle",
                        "Bounty state: a match is already in progress; waiting for it to end.");
                    break;
                case 4: // Maintenance
                    SetBountyPhase(BountyPhase.Maintenance, Monotonic.Now + 120.0, "maintenance",
                        "Bounty state: the mode is in maintenance; retrying later.", "warn");
                    break;
                default:
                    SetBountyPhase(BountyPhase.NeedInfo, Monotonic.Now + 30.0, "scanning");
                    break;
            }
        }

        private void HandleBountyRegisterReply(byte[] body)
        {
            EatChickenRegisterReply reply;
            try
            {
                reply = Protocol.ParseEatChickenPairingRegisterReply(body);
            }
            catch (ProtocolError exception)
            {
                Log($"Could not decode the Battle Royale registration reply: {exception.Message}", "warn");
                return;
            }

            if (reply.ErrorCode == 0)
            {
                lock (_bountyLock)
                {
                    _bountyFailures = 0;
                    _bountyError = 0;
                }

                SetBountyPhase(BountyPhase.Pairing, Monotonic.Now + 20.0, "registered",
                    "Bounty registration accepted; waiting for the match to start.");
                return;
            }

            if (reply.ErrorCode == 14012) // already in pairing
            {
                SetBountyPhase(BountyPhase.Pairing, Monotonic.Now + 20.0, "pairing",
                    "Bounty state: the account is already in the matchmaking queue.");
                return;
            }

            if (reply.ErrorCode == Protocol.EatChickenUnknownError)
            {
                // Error 14000: below the mode's power requirement, or no usable
                // hero/troop. Retrying only hammers the server, so this account
                // is marked Bounty OFF and left alone; the others keep going.
                _bountyUnavailable = true;
                _bountyAuto = false;
                lock (_bountyLock)
                {
                    _bountyError = Protocol.EatChickenUnknownError;
                }

                SetBountyPhase(BountyPhase.Off, 0, "unavailable",
                    "Bounty OFF for this account: the game reports error 14000 (below the Battle Royale " +
                    "power requirement, or no usable hero/troop). This account will not retry; " +
                    "the other accounts keep starting matches.", "error");
                return;
            }

            if (reply.ErrorCode == Protocol.EatChickenFormError)
            {
                // 14010: the cached formation itself was rejected. Drop it so
                // the next attempt re-picks a hero/troop instead of resending
                // the same refused army forever.
                lock (_bountyLock)
                {
                    _bountyArmy = null;
                    _bountySavedArmy = null;
                }
            }

            int failures;
            lock (_bountyLock)
            {
                _bountyFailures++;
                _bountyError = (int)reply.ErrorCode;
                failures = _bountyFailures;
            }

            var delay = failures switch
            {
                1 => 30.0,
                2 => 60.0,
                3 => 120.0,
                4 => 300.0,
                _ => 600.0
            };

            SetBountyPhase(BountyPhase.Failed, Monotonic.Now + delay, "error");
            var hint = reply.ErrorCode switch
            {
                Protocol.EatChickenFormError =>
                    "the game rejected the one-hero formation; this account may need a different hero/troop setup",
                Protocol.EatChickenUnknownError =>
                    "the account may be below the Battle Royale power requirement or own no usable hero/troop",
                14004 or 14005 => "the account already has a Battle Royale march or reached its march limit",
                14001 or 14002 => "the Battle Royale mode is not accepting entries right now",
                _ => "the game refused the registration"
            };
            Log($"Bounty registration failed (error {reply.ErrorCode}): {hint}. " +
                $"Retrying in {delay:0}s.", "warn");
        }

        private void HandleBountyPairingSucceed(byte[] body)
        {
            ulong regionId;
            try
            {
                regionId = Protocol.ParseEatChickenRegionId(body, "MsgGS2CLEatChickenPairingSucceedNotice");
            }
            catch (ProtocolError)
            {
                return;
            }

            lock (_bountyLock)
            {
                _bountyRegionId = regionId;
            }

            SetBountyPhase(BountyPhase.InBattle, Monotonic.Now + 30.0, "in_battle",
                $"Bounty match started (region {regionId}); entering with the one-troop formation.");

            var game = _game;
            if (game is null || regionId == 0)
                return;
            try
            {
                game.Send(Protocol.BuildEatChickenIntoInstanceRequest(regionId));
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or SocketException)
            {
                Log($"Could not enter the Bounty match: {exception.Message}", "warn");
            }
        }

        private void HandleBountyGameEnd(byte[] body)
        {
            ulong regionId = 0;
            try
            {
                regionId = Protocol.ParseEatChickenRegionId(body, "MsgGS2CLEatChickenGameEndDataNotice");
            }
            catch (ProtocolError)
            {
            }

            var delay = RandomDelay(20, 60);
            SetBountyPhase(BountyPhase.Ended, Monotonic.Now + delay, "ended",
                $"Bounty match ended{(regionId > 0 ? $" (region {regionId})" : string.Empty)}; " +
                $"next start in {delay:0}s.");
            lock (_bountyLock)
            {
                // The Bounty Ticket payout arrives as an item update just after
                // the end notice; that update feeds the last-reward number.
                _bountyRegionId = 0;
            }
        }

        private void HandleBountyPlayerDead()
        {
            // The march died but the match is still running. Wait for the match
            // to end instead of registering into a second game.
            SetBountyPhase(BountyPhase.InBattle, Monotonic.Now + RandomDelay(25, 40), "in_battle",
                "Bounty march was eliminated; waiting for the match to end.");
        }

        private static double RandomDelay(double minSeconds, double maxSeconds) =>
            minSeconds + Random.Shared.NextDouble() * Math.Max(0.0, maxSeconds - minSeconds);

        // ---- protocol frame routing ----------------------------------------

        // Debug frame logging is capped per account: a busy account (a big item
        // list, a map sync) would otherwise flood the window when 60 accounts
        // run at once. Dropped lines are reported instead of piling up.
        private const double DebugFrameLinesPerSecond = 12.0;
        private const double DebugFrameBurst = 40.0;
        private const int DebugFrameDumpBytes = 512;

        // The fleet-wide budget protects the window when many accounts run in
        // Debug at the same time; the per-account bucket below keeps one busy
        // account from using all of it.
        private const double DebugFleetLinesPerSecond = 180.0;
        private const double DebugFleetBurst = 200.0;

        private static readonly object DebugFleetLock = new();
        private static double _debugFleetAllowance;
        private static double _debugFleetLast;

        private readonly object _frameLogLock = new();
        private double _frameLogAllowance;
        private double _frameLogLast;
        private int _frameLogDropped;

        /// <summary>
        /// Debug-only: prints the decoded game message - the game's own name for
        /// the opcode plus its protobuf fields - which is what troubleshooting a
        /// protocol change needs. At any other level this returns immediately.
        /// </summary>
        private void LogFrame(ushort opcode, byte[] body)
        {
            if (!AppLog.IsDebug)
                return;
            if (opcode is Protocol.Ping or Protocol.Pong)
                return;

            int dropped;
            lock (_frameLogLock)
            {
                var now = Monotonic.Now;
                if (_frameLogLast <= 0)
                {
                    _frameLogLast = now;
                    _frameLogAllowance = DebugFrameBurst;
                }

                _frameLogAllowance = Math.Min(DebugFrameBurst,
                    _frameLogAllowance + (now - _frameLogLast) * DebugFrameLinesPerSecond);
                _frameLogLast = now;

                if (_frameLogAllowance < 1.0 || !TakeFleetDebugBudget())
                {
                    _frameLogDropped++;
                    return;
                }

                _frameLogAllowance -= 1.0;
                dropped = _frameLogDropped;
                _frameLogDropped = 0;
            }

            if (dropped > 0)
                Log($"{dropped} game message(s) skipped by the debug rate limit.", "debug");

            var fields = DescribeBody(body);
            Log(fields.Length == 0
                    ? $"0x{opcode:x4} {Protocol.Name(opcode)}"
                    : $"0x{opcode:x4} {Protocol.Name(opcode)} {fields}",
                "debug");
        }

        /// <summary>
        /// Shared across every account: how many debug lines the whole client
        /// may write per second. Without it, 60 accounts in Debug could queue
        /// thousands of lines while the window repaints.
        /// </summary>
        private static bool TakeFleetDebugBudget()
        {
            lock (DebugFleetLock)
            {
                var now = Monotonic.Now;
                if (_debugFleetLast <= 0)
                {
                    _debugFleetLast = now;
                    _debugFleetAllowance = DebugFleetBurst;
                }

                _debugFleetAllowance = Math.Min(DebugFleetBurst,
                    _debugFleetAllowance + (now - _debugFleetLast) * DebugFleetLinesPerSecond);
                _debugFleetLast = now;
                if (_debugFleetAllowance < 1.0)
                    return false;

                _debugFleetAllowance -= 1.0;
                return true;
            }
        }

        /// <summary>One-line protobuf description, bounded so a big frame stays one line.</summary>
        private static string DescribeBody(byte[] body)
        {
            if (body.Length == 0)
                return string.Empty;

            var slice = body.Length > DebugFrameDumpBytes
                ? body[..DebugFrameDumpBytes]
                : body;
            try
            {
                var dump = Protocol.Dump(slice)
                    .Replace("\r", string.Empty)
                    .Replace("\n", "; ");
                if (body.Length > slice.Length)
                    dump += $"; {body.Length - slice.Length} more byte(s)";
                return dump.Length <= 600 ? dump : dump[..600] + "…";
            }
            catch (Exception)
            {
                // A debug line must never be able to break the account thread.
                return $"bytes({body.Length}): {Convert.ToHexString(slice).ToLowerInvariant()}";
            }
        }

        private void ReceiveFrame(ushort opcode, byte[] body)
        {
            LogFrame(opcode, body);
            switch (opcode)
            {
                case Protocol.PlayerBaseNotice:
                    try
                    {
                        StorePlayerBase(Protocol.ParsePlayerBaseNotice(body));
                    }
                    catch (ProtocolError exception)
                    {
                        Log($"Could not decode the account base data: {exception.Message}", "warn");
                    }

                    break;
                case Protocol.MailNewNotice:
                    // A gathering march that came home mails its collect
                    // report; every other mail is ignored here.
                    HandleCollectReportMail(body);
                    break;
                case Protocol.SyncEntitiesNotice:
                    HandleSyncEntities(body);
                    break;
                case Protocol.ViewMapReply:
                    HandleViewMapReply(body);
                    break;
                case Protocol.CreateMarchReply:
                    HandleCreateMarchReply(body);
                    break;
                case Protocol.MarchRemoveNotice:
                    HandleMarchRemoveNotice(body);
                    break;
                case Protocol.StartMarchTimeDataNotice:
                    HandleStartMarchTimeDataNotice(body);
                    break;
                case Protocol.IntoRegionNotice:
                    HandleIntoRegionNotice(body);
                    break;
                case Protocol.EntityStopMoveNotice:
                    HandleEntityStopMove(body);
                    break;
                case Protocol.CityInfoReply:
                    HandleCityInfoReply(body);
                    break;
                case Protocol.CityBuildQueueNotice:
                    HandleCityBuildQueueNotice(body);
                    break;
                case Protocol.CityUpgradeReply:
                    HandleCityUpgradeReply(body);
                    break;
                case Protocol.CityBuildingUpdateNotice:
                    HandleCityBuildingUpdateNotice(body);
                    break;
                case Protocol.CityCreateBuildingReply:
                    HandleCityCreateBuildingReply(body);
                    break;
                case Protocol.AllTechNotice:
                    HandleAllTechNotice(body);
                    break;
                case Protocol.ResearchReply:
                    HandleResearchReply(body);
                    break;
                case Protocol.DealResearchReply:
                    HandleDealResearchReply(body);
                    break;
                case Protocol.KingdomBuffMainInfoReply:
                    HandleKingdomBuffReply(body);
                    break;
                case Protocol.RefineryNotice:
                    HandleRefineryNotice(body);
                    break;
                case Protocol.RefineryQueryReply:
                    HandleRefineryQueryReply(body);
                    break;
                case Protocol.RefineryPlantReply:
                    HandleRefineryPlantReply(body);
                    break;
                case Protocol.RefineryHarvestReply:
                    HandleRefineryHarvestReply(body);
                    break;
                case Protocol.RefineryGetBagResReply:
                    HandleRefineryGetBagResReply(body);
                    break;
                case Protocol.RefineryUplevReply:
                    HandleRefineryUplevReply(body);
                    break;
                case Protocol.GuildGiftDataNotice:
                    HandleGuildGiftData(body);
                    break;
                case Protocol.GuildGiftInfoUpdateNotice:
                    HandleGuildGiftInfoUpdate(body);
                    break;
                case Protocol.GuildGiftClaimReply:
                    try
                    {
                        var claim = Protocol.ParseGuildGiftClaimReply(body);
                        CompleteGiftStep(new GiftStepReply(
                            claim.ErrorCode, claim.ErrorCode == 0 ? 1 : 0, 0, 0, claim.Type, GiftStepKind.GiftClaim));
                    }
                    catch (ProtocolError)
                    {
                    }
                    break;
                case Protocol.GuildGiftClaimAllReply:
                    try
                    {
                        var claimAll = Protocol.ParseGuildGiftClaimAllReply(body);
                        CompleteGiftStep(new GiftStepReply(
                            claimAll.ErrorCode, claimAll.ClaimedCount, 0, 0, claimAll.Type, GiftStepKind.GiftClaimAll));
                    }
                    catch (ProtocolError)
                    {
                    }
                    break;
                case Protocol.AllianceFortClaimReply:
                    try
                    {
                        CompleteAllianceFortClaim(Protocol.ParseAllianceFortClaimReply(body));
                    }
                    catch (ProtocolError exception)
                    {
                        Log($"Could not decode the Alliance Fort claim reply: {exception.Message}", "warn");
                    }
                    break;
                case Protocol.PlayerAllActivityNotice:
                    HandlePlayerAllActivity(body);
                    break;
                case Protocol.PlayerActivityTaskUpdateNotice:
                    HandlePlayerActivityTaskUpdate(body);
                    break;
                case Protocol.ActivityAllTaskRewardReply:
                    try
                    {
                        var batch = Protocol.ParseActivityAllTaskRewardReply(body);
                        CompleteGiftStep(new GiftStepReply(
                            batch.ErrorCode, batch.ClaimedCount, batch.ActivityId, batch.SubId, 0, GiftStepKind.ActivityAll));
                    }
                    catch (ProtocolError)
                    {
                    }
                    break;
                case Protocol.NewMallAllActivityTaskDataNotify:
                    HandleNewMallAllActivityTasks(body);
                    break;
                case Protocol.NewMallActivityTaskDataNotify:
                    HandleNewMallActivityTask(body);
                    break;
                case Protocol.NewMallFetchAllTaskRewardReply:
                case Protocol.NewMallFetchTaskRewardReply:
                    try
                    {
                        var mall = Protocol.ParseNewMallFetchAllTaskRewardReply(body);
                        CompleteGiftStep(new GiftStepReply(
                            mall.ErrorCode, mall.ErrorCode == 0 ? 1 : 0, mall.ActivityId, 0, 0, GiftStepKind.MallFetch));
                    }
                    catch (ProtocolError)
                    {
                    }
                    break;
                case Protocol.GuildTechDataNotice:
                    HandleGuildTechData(body);
                    break;
                case Protocol.GuildTechDonateDataNotice:
                    HandleGuildTechDonateData(body);
                    break;
                case Protocol.GuildTechDailyRefreshNotice:
                    HandleGuildTechDailyRefresh(body);
                    break;
                case Protocol.GuildTechRecommendNotice:
                    HandleGuildTechRecommend(body);
                    break;
                case Protocol.GuildTechInfoUpdateNotice:
                    HandleGuildTechInfoUpdate(body);
                    break;
                case Protocol.GuildTechDonateReply:
                    try
                    {
                        var donated = Protocol.ParseGuildTechDonateReply(body);
                        StoreGuildTechDonateReply(donated);
                        CompleteAllianceTechStep(new AllianceTechStepReply(donated.ErrorCode, donated, null));
                    }
                    catch (ProtocolError)
                    {
                    }
                    break;
                case Protocol.GuildTechInfoReply:
                    try
                    {
                        var info = Protocol.ParseGuildTechInfoReply(body);
                        if (info.TechId != 0 && info.Info is { } techInfo)
                        {
                            lock (_guildTechLock)
                                _guildTechInfos[info.TechId] = techInfo;
                        }
                        CompleteAllianceTechStep(new AllianceTechStepReply(info.ErrorCode, null, info));
                    }
                    catch (ProtocolError)
                    {
                    }
                    break;
                case Protocol.CarriageCapacityReply:
                    HandleTransportCapacityReply(body);
                    break;
                case Protocol.CarriageCreateReply:
                    HandleTransportCreateReply(body);
                    break;
                case Protocol.ChickenTurntableNotice:
                    HandleChickenTurntableNotice(body);
                    break;
                case Protocol.ChickenTurntableReply:
                    HandleChickenTurntableReply(body);
                    break;
                case Protocol.GuildBaseInfoReply:
                    try
                    {
                        SetGuildState(Protocol.ParseGuildBaseInfoReply(body), "server");
                    }
                    catch (ProtocolError exception)
                    {
                        Log($"Could not decode the Alliance state: {exception.Message}", "warn");
                    }

                    break;
                case Protocol.GuildJoinNotice:
                    try
                    {
                        SetGuildState(Protocol.ParseGuildJoinNoticeState(body), "join notice");
                    }
                    catch (ProtocolError exception)
                    {
                        Log($"Could not decode the Alliance join notice: {exception.Message}", "warn");
                    }

                    break;
                case Protocol.GuildQuitNotice:
                    SetGuildState(new GuildState { Known = true }, "quit notice");
                    break;
                case Protocol.AllHeroNotice:
                    try
                    {
                        StoreHeroes(Protocol.ParseAllHeroNotice(body), replaceAll: true);
                    }
                    catch (ProtocolError exception)
                    {
                        Log($"Could not decode the hero roster: {exception.Message}", "warn");
                    }

                    break;
                case Protocol.UpdateHeroNotice:
                    HandleUpdateHeroNotice(body);
                    break;
                case Protocol.HeroAttrNotice:
                    HandleHeroAttrNotice(body);
                    break;
                case Protocol.AllArmyNotice:
                    try
                    {
                        StoreTroops(Protocol.ParseAllArmyNotice(body));
                    }
                    catch (ProtocolError exception)
                    {
                        Log($"Could not decode the army roster: {exception.Message}", "warn");
                    }

                    break;
                case Protocol.CarportVehicleBaseNotice:
                    try
                    {
                        StoreSpecialVehicles(Protocol.ParseCarportVehicleBaseNotice(body));
                    }
                    catch (ProtocolError exception)
                    {
                        Log($"Could not decode the special vehicle list: {exception.Message}", "warn");
                    }

                    break;
                case Protocol.CarportBaseNotice:
                    try
                    {
                        if (Protocol.ParseCarportBaseNotice(body) is { } carport)
                        {
                            // Debug only: the owned-vehicle list itself arrives
                            // with CarportVehicleBaseNotice above.
                            Log($"Custom Hub: level {carport.Level}, exp {carport.Exp:N0}, " +
                                $"function {(carport.IsFuncOpen ? "open" : "closed")}.", "debug");
                        }
                    }
                    catch (ProtocolError)
                    {
                        // The building presence from CityInfo stays authoritative.
                    }

                    break;
                case Protocol.AllItemNotice:
                    try
                    {
                        StoreItems(Protocol.ParseAllItemNotice(body));
                    }
                    catch (ProtocolError exception)
                    {
                        Log($"Could not decode the item list: {exception.Message}", "warn");
                    }

                    break;
                case Protocol.ItemUseReply:
                    HandleItemUseReply(body);
                    break;
                case Protocol.UpdateItemNotice:
                    try
                    {
                        if (Protocol.ParseUpdateItemNotice(body) is { } item)
                            StoreItemUpdate(item);
                    }
                    catch (ProtocolError exception)
                    {
                        Log($"Could not decode the item update: {exception.Message}", "warn");
                    }

                    break;
                case Protocol.EatChickenPairingInfoReply:
                    if (_bountyAuto)
                        HandleBountyPairingInfo(body);
                    break;
                case Protocol.EatChickenPairingRegisterReply:
                    if (_bountyAuto)
                        HandleBountyRegisterReply(body);
                    break;
                case Protocol.EatChickenPairingSucceedNotice:
                    if (_bountyAuto)
                        HandleBountyPairingSucceed(body);
                    break;
                case Protocol.EatChickenGameEndDataNotice:
                    if (_bountyAuto)
                        HandleBountyGameEnd(body);
                    break;
                case Protocol.EatChickenPlayerDeadNotice:
                    if (_bountyAuto)
                        HandleBountyPlayerDead();
                    break;
            }

            if (opcode is Protocol.GuildJoinReply or Protocol.GuildQuitReply or Protocol.GuildJoinNotice
                or Protocol.GuildQuitNotice or Protocol.GuildRecommendListReply or Protocol.GuildSearchReply)
            {
                try
                {
                    _guildReplies.Add((opcode, body));
                }
                catch (InvalidOperationException)
                {
                }
            }

            if (opcode is Protocol.GuildAssistUpdateNotice or Protocol.GuildAssistListReply
                or Protocol.GuildAssistHelpOtherReply)
            {
                HandleAllianceAssistFrame(opcode, body);
                if (AppLog.Allows("info"))
                    _emit("notice", Id, new JsonObject { ["name"] = Protocol.Name(opcode) });
            }
        }

        private byte[] WaitGuildActionReply(ushort opcode, double timeout = 12.0)
        {
            var deadline = Monotonic.Now + timeout;
            while (true)
            {
                var remaining = deadline - Monotonic.Now;
                if (remaining <= 0)
                    throw new TimeoutException("Timed out waiting for the alliance action reply.");
                if (!_guildReplies.TryTake(out var entry, TimeSpan.FromSeconds(remaining)))
                    throw new TimeoutException("Timed out waiting for the alliance action reply.");
                if (entry.Opcode == opcode)
                    return entry.Body;
            }
        }

        private void PerformGuildAction(string action, ulong? guildId, string? guildName)
        {
            var game = _game;
            if (game is null)
            {
                EmitGuildActionResult(action, false, guildId, guildName,
                    "Connect this account before changing its alliance.");
                return;
            }

            byte[] request;
            ushort expectedOpcode;
            ushort expectedNotice;
            if (action is "join" or "join_by_name")
            {
                if (action == "join_by_name")
                {
                    if (string.IsNullOrWhiteSpace(guildName))
                    {
                        EmitGuildActionResult(action, false, guildId, guildName, "Enter an Alliance TAG.");
                        return;
                    }
                }
                else
                {
                    if (guildId is null)
                    {
                        EmitGuildActionResult(action, false, guildId, guildName, "Enter a numeric Alliance ID.");
                        return;
                    }

                    try
                    {
                        Protocol.BuildGuildJoinRequest(guildId.Value);
                    }
                    catch (Exception exception)
                    {
                        EmitGuildActionResult(action, false, guildId, guildName, exception.Message);
                        return;
                    }
                }

                if (action == "join_by_name")
                {
                    expectedOpcode = Protocol.GuildJoinReply;
                    expectedNotice = Protocol.GuildJoinNotice;
                    request = Array.Empty<byte>();
                }
                else
                {
                    request = Protocol.BuildGuildJoinRequest(guildId!.Value);
                    expectedOpcode = Protocol.GuildJoinReply;
                    expectedNotice = Protocol.GuildJoinNotice;
                }
            }
            else if (action == "leave")
            {
                request = Protocol.BuildGuildQuitRequest();
                expectedOpcode = Protocol.GuildQuitReply;
                expectedNotice = Protocol.GuildQuitNotice;
            }
            else
            {
                throw new ArgumentException("Unknown alliance action.");
            }

            DrainGuildReplies();
            GuildInfo? resolvedGuild = null;
            try
            {
                if (action == "join_by_name")
                {
                    var tagMatch = Regex.Match(
                        guildName!.Trim(),
                        @"\[([^\]]+)\]\s*(.+)",
                        RegexOptions.CultureInvariant,
                        TimeSpan.FromMilliseconds(250));
                    var tag = tagMatch.Success ? tagMatch.Groups[1].Value : guildName!.Trim();
                    game.Send(Protocol.BuildGuildSearchRequest(tag));
                    var searchReply = WaitGuildActionReply(Protocol.GuildSearchReply);
                    var guilds = Protocol.ParseGuildSearchReply(searchReply);
                    resolvedGuild = FindSearchedGuild(guildName!, guilds);
                    guildId = resolvedGuild.Id;
                    request = Protocol.BuildGuildJoinRequest(guildId.Value);
                }

                game.Send(request);
                var gotReply = false;
                var gotNotice = false;
                var replyAt = 0.0;
                var deadline = Monotonic.Now + 12.0;
                while (true)
                {
                    // A valid reply (error 0, right guild) is authoritative:
                    // the notice is only confirmatory, so after a short grace
                    // period without it we still report success and refresh
                    // the guild state below instead of a false timeout.
                    if (gotReply && (gotNotice || Monotonic.Now - replyAt >= 3.0))
                        break;
                    var waitUntil = gotReply ? replyAt + 3.0 : deadline;
                    var remaining = waitUntil - Monotonic.Now;
                    if (remaining <= 0)
                    {
                        if (gotReply)
                            break;
                        throw new TimeoutException("Timed out waiting for the alliance action reply.");
                    }

                    if (!_guildReplies.TryTake(out var entry, TimeSpan.FromSeconds(remaining)))
                    {
                        if (gotReply)
                            break;
                        throw new TimeoutException("Timed out waiting for the alliance action reply.");
                    }
                    if (entry.Opcode == expectedOpcode)
                    {
                        if (action is "join" or "join_by_name")
                        {
                            var (replyGuildId, replyError) = Protocol.ParseGuildJoinReplyDetails(entry.Body);
                            if (replyError != 0)
                            {
                                throw new InvalidOperationException(
                                    $"The game server rejected the Alliance join (error {replyError}).");
                            }

                            if (replyGuildId != guildId!.Value)
                            {
                                throw new InvalidOperationException(
                                    "The server reply did not confirm the requested Alliance ID.");
                            }
                        }
                        else
                        {
                            var quitError = Protocol.ParseGuildQuitReplyError(entry.Body);
                            if (quitError != 0)
                            {
                                throw new InvalidOperationException(
                                    $"The game server rejected leaving the Alliance (error {quitError}).");
                            }
                        }

                        gotReply = true;
                        replyAt = Monotonic.Now;
                        continue;
                    }

                    if (entry.Opcode == expectedNotice)
                    {
                        if (action is "join" or "join_by_name")
                        {
                            var noticeGuildId = Protocol.ParseGuildJoinNotice(entry.Body);
                            if (noticeGuildId != guildId!.Value)
                                continue;
                        }

                        gotNotice = true;
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or TimeoutException or ProtocolError
                                                  or InvalidOperationException or ArgumentException
                                                  or SocketException or ObjectDisposedException)
            {
                var message = exception is TimeoutException
                    ? "Timed out waiting for the alliance action reply."
                    : exception.Message;
                EmitGuildActionResult(action, false, guildId, guildName, message);
                return;
            }

            if (action is "join" or "join_by_name")
            {
                // The join notice normally arrives with the reply; refresh the
                // state anyway so a slow notice cannot leave the account guildless.
                if (IsHelpEnabled())
                    EmitHelpState("waiting", true);
                ScheduleGuildRefresh();
            }
            else
            {
                SetGuildState(new GuildState { Known = true }, "leave");
                ScheduleGuildRefresh();
            }

            EmitGuildActionResult(action, true, guildId, guildName, null, resolvedGuild?.Name);
        }

        private void EmitGuildActionResult(string action, bool success, ulong? guildId, string? guildName,
            string? error, string? resolvedGuildName = null)
        {
            var data = new JsonObject
            {
                ["action"] = action,
                ["success"] = success,
                ["guild_id"] = guildId is null ? null : JsonValue.Create(guildId.Value),
                ["guild_name"] = resolvedGuildName ?? guildName
            };
            if (error is not null)
                data["error"] = error;
            _emit("guild_action_result", Id, data);
        }

        private void DrainGuildReplies()
        {
            while (_guildReplies.TryTake(out _))
            {
            }
        }

        // ---- connection -----------------------------------------------------

        private void StartReader(GameClient game)
        {
            // Generation-scoped: a reader from a previous session must exit
            // even though the new session resets _stopReader to false.
            var generation = Interlocked.Increment(ref _sessionGeneration);
            _stopReader = false;
            bool IsCurrent() => generation == Volatile.Read(ref _sessionGeneration) && !_stopReader;
            var reader = new Thread(() =>
            {
                var nextPing = Monotonic.Now + 15.0;
                var nextGuildCheck = Monotonic.Now + 30.0;
                string? disconnected = null;
                while (IsCurrent())
                {
                    (ushort Opcode, byte[] Body) frame;
                    try
                    {
                        frame = game.Recv(0.25);
                    }
                    catch (TimeoutException)
                    {
                        PollHelpRetry();
                        // Keep the Alliance state fresh: a join made while this
                        // session is open must resume Auto Help without a reconnect.
                        if (Monotonic.Now >= nextGuildCheck)
                        {
                            RequestGuildState();
                            nextGuildCheck = Monotonic.Now + 30.0;
                        }

                        if (Monotonic.Now >= nextPing)
                        {
                            try
                            {
                                game.Send(Protocol.BuildPing());
                            }
                            catch (Exception exception) when (exception is IOException or ObjectDisposedException
                                                               or SocketException)
                            {
                                disconnected = $"Heartbeat send failed: {exception.Message}";
                                break;
                            }

                            nextPing = Monotonic.Now + 15.0;
                        }

                        continue;
                    }
                    catch (Exception exception) when (exception is ServerClosedException or IOException
                                                       or SocketException or ObjectDisposedException)
                    {
                        disconnected = $"Game server disconnected: {exception.Message}";
                        break;
                    }
                    catch (Exception exception)
                    {
                        // A handler failure must end this session cleanly
                        // (disconnect cleanup below), never kill the reader
                        // thread and leave a zombie connection behind.
                        disconnected = $"Game server disconnected: {exception.Message}";
                        break;
                    }

                    if (frame.Opcode == Protocol.Ping)
                    {
                        try
                        {
                            game.Send(Protocol.BuildPong());
                        }
                        catch (Exception exception) when (exception is IOException or ObjectDisposedException
                                                           or SocketException)
                        {
                            disconnected = $"Heartbeat send failed: {exception.Message}";
                            break;
                        }

                        continue;
                    }

                    if (frame.Opcode == Protocol.Pong)
                        continue;
                    // Every other frame was already dispatched by
                    // GameClient.OnFrame while it was decoded. Dispatching it
                    // again here would run each notice (help, guild state,
                    // Bounty) twice.
                }

                if (disconnected is not null && IsCurrent())
                {
                    if (ReferenceEquals(_game, game))
                        _game = null;
                    // The server dropped us (not a user disconnect): clear the
                    // in-flight request state so a reconnect cannot misread a
                    // stale pending GrowUP/spin/gift step from the dead session
                    // (e.g. a GrowUP upgrade sent just before the drop would
                    // otherwise "pause" city upgrades forever on reconnect).
                    // Enabled flags stay as the user set them, so features
                    // resume from the fresh snapshots of the new session.
                    ClearInFlightAfterServerDrop();
                    EmitCityQueueState();
                    game.Close();
                    DisableAllianceAutoHelp("off");
                    _emit("connection", Id, new JsonObject
                    {
                        ["connected"] = false,
                        ["message"] = disconnected
                    });
                }
            })
            { IsBackground = true, Name = $"recv-{Id}" };
            _reader = reader;
            reader.Start();
        }

        private void Connect(string capturePath, string? customServerHost)
        {
            var generation = Volatile.Read(ref _sessionGeneration);
            bool Superseded() => _shutdown || generation != Volatile.Read(ref _sessionGeneration);

            // Remember how this session connects so the Auto Disconnect For
            // Next Farm cycle can reconnect the same way (custom host included).
            if (!string.IsNullOrWhiteSpace(capturePath))
                _lastCapturePath = capturePath;
            _lastCustomServerHost = customServerHost;

            if (_game is not null)
            {
                Log("Already connected.");
                return;
            }

            lock (_helpLock)
            {
                _helpEnabled = false;
                _lastListRequest = 0.0;
                _lastHelpRequest = 0.0;
            }

            DrainGuildReplies();
            lock (_itemLock)
            {
                // A new session starts with an empty card; the first
                // MsgGS2CLAllItemNotice fills in the real balance and the bag.
                _bountyTickets = 0;
                _bountyTicketLastReward = 0;
                _bountyTicketKnown = false;
                _bagItems.Clear();
                _bagKnown = false;
            }

            // A fresh session may be a fixed account: the 14000 lock and the
            // data of the previous session start over.
            _bountyUnavailable = false;
            _turntableActivityId = Protocol.BountyTurntableActivityId;
            _turntableActivityFromServer = false;
            lock (_playerLock)
            {
                _playerBase = null;
            }

            _stats.Reset();
            lock (_refineryLock)
            {
                _refineryInfo = null;
                _refineryVersion++;
                _refineryPendingAction = null;
                _refineryEnabled = false;
                _refineryUplevAttempted = null;
                _refineryBuildingKnown = false;
                _refineryBuildingPresent = false;
            }

            if (!File.Exists(capturePath))
                throw new ArgumentException("captured_f3.json not found. Import a capture file first.");
            using var captureDocument = JsonDocument.Parse(File.ReadAllText(capturePath));
            var capture = captureDocument.RootElement;
            var request = capture.TryGetProperty("ls_request", out var requestElement) &&
                          requestElement.ValueKind == JsonValueKind.Object
                ? requestElement
                : default;

            var source = capture.TryGetProperty("source", out var sourceElement) &&
                         sourceElement.ValueKind == JsonValueKind.String
                ? sourceElement.GetString()
                : null;
            if (source == "selenium_igg_embed_result" ||
                capture.TryGetProperty("platform_token", out _))
            {
                throw new ArgumentException("This is a platform-token capture, not a game LoginServer capture.");
            }

            var account = ReadIdentifier(request, "account");
            var webSession = ReadText(request, "web_session");
            var udid = ReadText(request, "udid");
            var loginServer = ReadText(request, "login_server");
            if (account is null || string.IsNullOrEmpty(webSession) || string.IsNullOrEmpty(udid))
            {
                throw new ArgumentException(
                    "Capture is missing the LoginServer account/session/device fields.");
            }

            var deviceId = ReadText(capture, "device_id");
            if (string.IsNullOrEmpty(deviceId))
                throw new ArgumentException("Capture is missing the GameServer device id.");
            // The client version is deliberately not required or sent: 1.62
            // servers accept the GameServer login without field 10, so a
            // capture taken on an older build keeps working after an update.

            Log("Connecting to LoginServer; session values are kept private.");
            var loginFrame = Protocol.LsLogin(account.Value, webSession!, udid!,
                campId: ReadNumber(request, "camp_id") ?? 0,
                areaId: ReadNumber(request, "area_id") ?? 0,
                gameId: ReadText(request, "game_id") ?? Protocol.DefaultGameId,
                language: ReadNumber(request, "language") ?? 1,
                mac: ReadText(request, "mac") ?? string.Empty,
                beManagedId: ReadNumber(request, "be_managed_id") ?? 0,
                aiRobot: (ReadNumber(request, "ai_robot") ?? 0) != 0);

            byte[]? reply = null;
            Exception? lastError = null;
            var attempted = LoginServerCandidates(loginServer!);
            for (var index = 0; index < attempted.Count; index++)
            {
                var (loginHost, loginPort) = attempted[index];
                var login = new GameClient(loginHost, loginPort, index == 0 ? 10.0 : 4.0);
                try
                {
                    login.Connect();
                }
                catch (Exception exception) when (exception is SocketException or IOException or TimeoutException)
                {
                    lastError = exception;
                    if (index + 1 < attempted.Count)
                    {
                        Log($"LoginServer {loginHost}:{loginPort} is unreachable ({exception.Message}); " +
                            "trying the next known route.", "warn");
                    }

                    continue;
                }

                try
                {
                    login.Send(loginFrame);
                    try
                    {
                        var (body, _) = login.WaitFor(
                            Protocol.LsLoginReply, 10.0);
                        reply = body;
                    }
                    catch (TimeoutException)
                    {
                        throw new InvalidOperationException(
                            "LoginServer did not reply; check capture freshness and network.");
                    }

                    break;
                }
                finally
                {
                    login.Close();
                }
            }

            if (reply is null)
            {
                var detail = lastError is not null ? $" Last error: {lastError.Message}" : string.Empty;
                throw new InvalidOperationException(
                    "No LoginServer route was reachable; check the network or record a fresh capture." + detail);
            }

            var session = Protocol.ParseLsLoginReply(reply);
            if (session.ErrorCode is not null and not 0)
                throw new LoginSessionRejectedException(
                    $"LoginServer rejected the session (error {session.ErrorCode}).", session.ErrorCode);
            if (string.IsNullOrEmpty(session.LoginSession))
                throw new InvalidOperationException("LoginServer returned no fresh game session.");
            var playerId = session.PlayerId is not null and not 0 ? session.PlayerId.Value : account.Value;
            lock (_farmLock)
            {
                _farmPlayerId = playerId;
                _farmKingdomId = session.KingdomId is ulong kingdomId && kingdomId <= uint.MaxValue
                    ? (uint)kingdomId
                    : 0;
                _farmRegionId = 0;
                _farmNodes.Clear();
                // D1: a reconnect invalidates every confirmed march from the
                // previous session. Targets that are not seen again at the node
                // are lost; the fresh session must not inherit them.
                _farmTargets.ClearTargets();
                _farmTargets.ClearExclusions();
                _farmOutcomeUnknownSinceUtc.Clear();
                _farmRecalledSlots.Clear();
                _farmVehicleDisabledSlots.Clear();
                _farmMarchEntities.Clear();
                _farmMarchBusy.Clear();
                _farmMarchSlots.Clear();
                _farmHumanSimDispatchAt.Clear();
                _farmHasCastlePosition = false;
                _farmWaitingMapSinceUtc = DateTime.MinValue;
                _farmMapUnknownReported = false;
                _farmLastMapRequestUtc = DateTime.MinValue;
                _farmLastMapNoticeUtc = DateTime.MinValue;
            }

            _farmReplyGate.DiscardStale();

            string host;
            int port;
            string? routeHost = null;
            var literal = true;
            if (customServerHost is not null)
            {
                (host, port) = CustomServerEndpoint(capture, customServerHost);
                Log($"Using custom GameServer endpoint {host}:{port}.");
            }
            else
            {
                (host, port) = ResolveGameServerAddress(capture, session, EdgeTable.Value);
                routeHost = host;
                literal = IPAddress.TryParse(host, out _);
                if (!literal)
                {
                    RouteChoice picked;
                    try
                    {
                        picked = EdgeRoute.ResolveRouteAsync(host, port).GetAwaiter().GetResult();
                    }
                    catch (RouteError exception)
                    {
                        throw new InvalidOperationException(
                            $"GameServer {routeHost}:{port} is not reachable from this network: {exception.Message}");
                    }

                    host = picked.Ip;
                    if (picked.Source == "system")
                        Log($"GameServer {routeHost}:{port} -> {host} (system DNS).");
                    else
                    {
                        Log($"GameServer {routeHost}:{port} -> {host} " +
                            $"(via {picked.Source}; system DNS answers were not reachable).", "warn");
                    }
                }
            }

            Log("Connecting to the GameServer and initializing the account session.");
            var game = new GameClient(host, port, 10.0)
            {
                OnFrame = ReceiveFrame
            };
            try
            {
                try
                {
                    game.Connect();
                }
                catch (Exception exception) when (exception is SocketException or IOException or TimeoutException)
                {
                    if (routeHost is null || literal)
                        throw;
                    EdgeRoute.ClearRouteCache();
                    var picked = EdgeRoute.ResolveRouteAsync(routeHost, port, useCache: false).GetAwaiter().GetResult();
                    if (picked.Ip == host)
                        throw;
                    Log($"First GameServer address failed; retrying {routeHost} via {picked.Ip}.", "warn");
                    host = picked.Ip;
                    game = new GameClient(host, port, 10.0) { OnFrame = ReceiveFrame };
                    game.Connect();
                }

                game.Login(playerId, session.LoginSession!, deviceId!);
                if (Superseded())
                {
                    game.Close();
                    Log("Connect aborted: the account was disconnected or removed while connecting.", "warn");
                    return;
                }

                if (game.LoginError is not null and not 0)
                    throw new LoginSessionRejectedException(
                        $"GameServer rejected login (error {game.LoginError}).", game.LoginError);
                var worldDeadline = Monotonic.Now + 5.0;
                while (game.ArmyId is null && Monotonic.Now < worldDeadline)
                {
                    try
                    {
                        game.Recv(Math.Min(0.25, worldDeadline - Monotonic.Now));
                    }
                    catch (TimeoutException)
                    {
                        continue;
                    }
                }

                // The world/army data rides the pushes right after login, so
                // give it that short grace window above — then ALWAYS run the
                // full handshake (novice record + startup burst) and the
                // guild/city queries, exactly like the real client. There is
                // no degraded session mode: if the army id has not been
                // announced yet, the handshake keeps learning it from the
                // pushes it drains, and the reader thread keeps learning the
                // region/castle afterwards. The farm waits for those signals
                // (and says so) instead of being disabled for the whole
                // session because one push was slow at connect time.
                Log("Game login accepted; completing the world handshake.");
                game.Handshake(playerId: playerId, burst: true, timeout: 10.0, quiet: 1.0);
                var until = Monotonic.Now + 2.0;
                while (Monotonic.Now < until)
                {
                    try
                    {
                        game.Recv(Math.Min(0.25, until - Monotonic.Now));
                    }
                    catch (TimeoutException)
                    {
                        continue;
                    }
                }

                var guild = QueryGuildState(game);
                if (guild is null)
                    Log("Could not read this account's Alliance state; Auto Help will ask again later.", "warn");
                else
                    SetGuildState(guild, "login");

                if (Superseded())
                {
                    game.Close();
                    Log("Connect aborted: the account was disconnected or removed while connecting.", "warn");
                    return;
                }

                _game = game;
                StartReader(game);
                _onConnected?.Invoke();
                RequestCityInfo();
                EmitCityQueueState();
                _emit("connection", Id, new JsonObject
                {
                    ["connected"] = true,
                    ["player_id"] = JsonValue.Create(playerId),
                    ["army_id"] = game.ArmyId is null ? null : JsonValue.Create(game.ArmyId.Value),
                    ["guild_known"] = guild?.Known ?? false,
                    ["in_guild"] = guild?.InGuild ?? false,
                    ["guild_name"] = guild?.DisplayName ?? string.Empty
                });
                Log("Connected and ready for Alliance actions.");


            }
            catch (Exception)
            {
                game.Close();
                throw;
            }
        }

        /// <summary>
        /// Drop request state that belongs to the dead session after a
        /// server-side disconnect. Mirrors the pending-clearing half of
        /// <see cref="StopGrowUp"/> (without disabling GrowUP) so reconnecting
        /// re-plans from fresh server snapshots instead of pausing on the
        /// stale "no confirmation" timer of an upgrade sent before the drop.
        /// </summary>
        private void ClearInFlightAfterServerDrop()
        {
            lock (_growUpLock)
            {
                _growUpProbePending = false;
                _growUpSent = null;
                _growUpSentCreate = null;
                if (_growUpHeroPending is not null)
                {
                    _growUpHeroStateUnknown = true;
                    _growUpHeroBagRefreshSeen = false;
                    _growUpHeroRosterRefreshSeen = false;
                }
                _growUpHeroPending = null;
                _growUpResourceOperation = null;
                _techWork = null;
                _growUpDealSent = false;
                _growUpResearchSentTech = 0;
                _manualHeroExpUsesPending.Clear();
            }

            CancelSpinPending();
            CompleteGiftStep(new GiftStepReply(-1, 0, 0, 0, 0), force: true);
            CompleteAllianceTechStep(new AllianceTechStepReply(-1, null, null), force: true);
            CompleteAllianceFortClaim(new AllianceFortClaimResult(Array.Empty<ResourceGrant>(), -1));
        }

        private void Disconnect(string message = "Disconnected by user.")
        {
            // Invalidate any in-flight Connect/reader from the old session.
            Interlocked.Increment(ref _sessionGeneration);
            StopCityGrowth("City growth stopped because the account disconnected.", report: false);
            StopGrowUp("GrowUP stopped because the account disconnected.", report: false);
            StopRefinery("Refinery automation stopped because the account disconnected.", report: false);
            lock (_refineryLock)
            {
                _refineryInfo = null;
                _refineryVersion++;
                _refineryPendingAction = null;
                _refineryUplevAttempted = null;
                _refineryBuildingKnown = false;
                _refineryBuildingPresent = false;
            }

            EmitRefineryBuilding();
            bool hadHeroes;
            lock (_bountyLock)
            {
                hadHeroes = _heroes.Count > 0;
                _heroes.Clear();
                _heroRosterKnown = false;
                _specialVehicles.Clear();
                _specialVehiclesKnown = false;
            }
            if (hadHeroes)
                _emit("heroes", Id, new JsonObject { ["heroes"] = new JsonArray() });

            CompleteGiftStep(new GiftStepReply(-1, 0, 0, 0, 0), force: true);
            CompleteAllianceFortClaim(new AllianceFortClaimResult(Array.Empty<ResourceGrant>(), -1));
            lock (_giftStateLock)
            {
                _giftCollectTcs?.TrySetResult(new GiftCollectOutcome { Error = "disconnected" });
                _giftCollectTcs = null;
            }
            lock (_guildTechLock)
            {
                _guildTechInfos.Clear();
                _guildTechSkills.Clear();
                _guildTechRecommendedId = 0;
                _guildTechRecommendedIsSkill = false;
                _guildTechResearchTechId = 0;
                _guildTechUsingSkillId = 0;
                _guildTechSkillEndTime = 0;
                _guildTechSnapshotReceived = false;
                _guildTechDonateInfo = null;
                _allianceTechTcs?.TrySetResult(new AllianceTechOutcome { Error = "disconnected" });
                _allianceTechTcs = null;
            }
            CompleteAllianceTechStep(new AllianceTechStepReply(-1, null, null), force: true);
            lock (_cityGrowthLock)
            {
                _citySnapshot = null;
            }

            lock (_growUpLock)
            {
                _techLevels.Clear();
                _techWork = null;
                _techKnown = false;
                _growUpDealSent = false;
                _growUpResearchSentTech = 0;
                _manualHeroExpUsesPending.Clear();
            }

            _autoSpin = false;
            _spinWorkerStop = true;
            CancelSpinPending();

            if (_spinStateName != "off")
                EmitSpinState("off", false);

            bool hadPlayerBase;
            lock (_playerLock)
            {
                hadPlayerBase = _playerBase is not null;
                _playerBase = null;
            }

            if (hadPlayerBase)
                EmitPlayerBase(null);

            _stats.Reset();

            bool hadBag;
            lock (_itemLock)
            {
                hadBag = _bagKnown || _bagItems.Count > 0;
                _bagItems.Clear();
                _bagKnown = false;
            }

            if (hadBag)
                EmitBagItems();

            bool hadTransport;
            lock (_transportLock)
            {
                hadTransport = _tradingPostKnown || _castles.Count > 0;
                _castles.Clear();
                _tradingPostKnown = false;
                _tradingPostLevel = 0;
                _cityInfoRequested = false;
            }

            lock (_carriageLock)
            {
                _carriagePending.Clear();
            }

            if (hadTransport)
                EmitTransportInfo();

            lock (_farmLock)
            {
                _farmRegionId = 0;
                _farmNodes.Clear();
                _farmHasCastlePosition = false;
                // D1: drop every target of the dead session so stale confirmed
                // marches cannot pin slots after a reconnect.
                _farmTargets.ClearTargets();
                _farmTargets.ClearExclusions();
                _farmOutcomeUnknownSinceUtc.Clear();
                _farmMarchBusy.Clear();
                _farmMarchSlots.Clear();
                _farmHumanSimDispatchAt.Clear();
                _farmWaitingMapSinceUtc = DateTime.MinValue;
                _farmMapUnknownReported = false;
                _farmLastMapNoticeUtc = DateTime.MinValue;
                _farmLastNoNodeNoticeUtc = DateTime.MinValue;
                _farmLastMapRequestUtc = DateTime.MinValue;
                // The session the worker was dispatching on is gone: stop it so a
                // dead session can no longer request maps or emit waiting states.
                // A re-applied plan on the next connect restarts (or reuses) it.
                _farmWorkerStop = true;
            }

            _farmWake.Set();

            DisableAllianceAutoHelp();
            _stopReader = true;
            _reader = null;
            var game = _game;
            _game = null;
            EmitCityQueueState();
            DrainGuildReplies();
            lock (_guildLock)
            {
                _guild = GuildState.Unknown;
            }

            SetBountyPhase(BountyPhase.Off, 0, _bountyAuto ? "waiting_for_connection" : "off");
            if (game is not null)
            {
                game.Close();
                _emit("connection", Id, new JsonObject
                {
                    ["connected"] = false,
                    ["message"] = message
                });
            }
        }

        public void Shutdown()
        {
            _shutdown = true;
            _bountyWorkerStop = true;
            _bountyAuto = false;
            _growUpWorkerStop = true;
            _growUpEnabled = false;
            _refineryWorkerStop = true;
            _refineryEnabled = false;
            CancelFarmAutoCycle();
            _spinWorkerStop = true;
            _autoSpin = false;
            CancelSpinPending();
            _farmWorkerStop = true;
            _farmWake.Set();
            lock (_farmLock)
            {
                _farmTargets.ClearAll();
                _farmOutcomeUnknownSinceUtc.Clear();
                _farmMarchBusy.Clear();
                _farmMarchSlots.Clear();
            }

            Disconnect();
            try
            {
                _queue.CompleteAdding();
            }
            catch (ObjectDisposedException)
            {
            }

            JoinQuietly(_reader, 1000);
            JoinQuietly(_farmWorker, 500);
            JoinQuietly(_spinWorker, 500);
            JoinQuietly(_bountyWorker, 500);
            JoinQuietly(_growUpWorker, 500);
            JoinQuietly(_refineryWorker, 500);
            if (!ReferenceEquals(Thread.CurrentThread, _worker))
                JoinQuietly(_worker, 2000);
        }

        private void JoinQuietly(Thread? thread, int milliseconds)
        {
            if (thread is null || ReferenceEquals(Thread.CurrentThread, thread))
                return;
            try
            {
                thread.Join(milliseconds);
            }
            catch (Exception)
            {
            }
        }

        // ---- capture helpers -------------------------------------------------

        private static string? ReadText(JsonElement element, string property)
        {
            if (element.ValueKind != JsonValueKind.Object)
                return null;
            if (!element.TryGetProperty(property, out var value))
                return null;
            return value.ValueKind == JsonValueKind.String ? value.GetString() : value.ToString();
        }

        private static ulong? ReadNumber(JsonElement element, string property)
        {
            if (element.ValueKind != JsonValueKind.Object)
                return null;
            if (!element.TryGetProperty(property, out var value))
                return null;
            return value.ValueKind switch
            {
                JsonValueKind.Number when value.TryGetUInt64(out var number) => number,
                JsonValueKind.String when ulong.TryParse(value.GetString(), out var number) => number,
                _ => null
            };
        }

        private static ulong? ReadIdentifier(JsonElement element, string property)
        {
            if (element.ValueKind != JsonValueKind.Object)
                return null;
            if (!element.TryGetProperty(property, out var value))
                return null;
            return value.ValueKind switch
            {
                JsonValueKind.Number when value.TryGetUInt64(out var number) => number,
                JsonValueKind.String when ulong.TryParse(value.GetString(), out var number) => number,
                _ => null
            };
        }
    }

    /// <summary>The decoded edge table, loaded once when the backend starts.</summary>
    private static readonly Lazy<EdgeTable?> EdgeTable = new(LoadEdgeTable);

    private static EdgeTable? LoadEdgeTable()
    {
        try
        {
            // The table is embedded in the executable; no external file is needed.
            return EdgeRoute.LoadTable();
        }
        catch (Exception)
        {
            // A missing table is not fatal: edge_route falls back to the
            // kingdom/port formula.
            return null;
        }
    }
}
