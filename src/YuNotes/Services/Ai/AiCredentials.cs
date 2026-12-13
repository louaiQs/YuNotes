using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace YuNotes.Services.Ai;

/// <summary>A ChatGPT account the user signed in with. After signing out the
/// tokens are gone but the account stays listed, because OpenAI ties the issued
/// client id to it and wants it reused for the next sign-in.</summary>
public sealed class ChatGptAccount
{
    public string ClientId { get; set; } = "";
    public string Subject { get; set; } = "";
    public string Email { get; set; } = "";
    public string AccessToken { get; set; } = "";
    public string RefreshToken { get; set; } = "";
    public string IdToken { get; set; } = "";
    public string Scope { get; set; } = "";
    public DateTime ExpiresUtc { get; set; }

    public bool SignedIn => RefreshToken.Length > 0 || AccessToken.Length > 0;
}

/// <summary>
/// The user's AI keys, sign-ins and choice of service. Kept in a file of their own that Windows
/// encrypts for this user (DPAPI), never in settings.json: settings go into
/// backups, and these must not. The file is useless on another PC or account.
/// </summary>
public sealed class AiCredentials
{
    public sealed class Data
    {
        public string OpenAiKey { get; set; } = "";
        public string GeminiKey { get; set; } = "";
        public string ClaudeKey { get; set; } = "";
        // Newest last. The last signed-in one is the account in use.
        public List<ChatGptAccount> ChatGptAccounts { get; set; } = new();
        // Names this PC to OpenAI ("ext_agent_host_id"): random, made once.
        public string HostId { get; set; } = "";

        // Not secret, but kept here too: these belong to this PC's connection,
        // so a restored backup or an Undo in Settings must not change them.
        public AiProviderKind Provider { get; set; }
        public Dictionary<string, string> ModelIds { get; set; } = new();
        public List<AiModel> PlanModels { get; set; } = new();
        public string SpendMonth { get; set; } = "";
        public double SpendUsd { get; set; }
        public bool PlanNoteSeen { get; set; }
    }

    private static readonly byte[] s_entropy = Encoding.UTF8.GetBytes("YuNotes AI credentials v1");
    private readonly string _path;
    private readonly object _lock = new();
    private Data? _data;

    public AiCredentials(string? path = null)
    {
        _path = path ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                     "YuNotes", "ai-credentials.bin");
    }

    private Data Current
    {
        get
        {
            if (_data is not null) return _data;
            try
            {
                if (File.Exists(_path))
                {
                    var plain = ProtectedData.Unprotect(File.ReadAllBytes(_path), s_entropy, DataProtectionScope.CurrentUser);
                    _data = JsonSerializer.Deserialize<Data>(plain);
                }
            }
            catch { /* another user's file, or damaged: connect again */ }
            return _data ??= new Data();
        }
    }

    private void Save()
    {
        var bytes = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(Current), s_entropy, DataProtectionScope.CurrentUser);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temp = _path + ".tmp";
        File.WriteAllBytes(temp, bytes);
        File.Move(temp, _path, overwrite: true);
    }

    public T Read<T>(Func<Data, T> read) { lock (_lock) return read(Current); }

    public void Update(Action<Data> change)
    {
        lock (_lock)
        {
            change(Current);
            Save();
        }
    }

    public string KeyFor(AiProviderKind kind)
    {
        lock (_lock)
            return kind switch
            {
                AiProviderKind.ChatGpt => Current.OpenAiKey,
                AiProviderKind.Gemini => Current.GeminiKey,
                AiProviderKind.Claude => Current.ClaudeKey,
                _ => "",
            };
    }

    public void SetKey(AiProviderKind kind, string key)
    {
        lock (_lock)
        {
            key = key.Trim();
            switch (kind)
            {
                case AiProviderKind.ChatGpt: Current.OpenAiKey = key; break;
                case AiProviderKind.Gemini: Current.GeminiKey = key; break;
                case AiProviderKind.Claude: Current.ClaudeKey = key; break;
            }
            Save();
        }
    }

    /// <summary>The signed-in ChatGPT account, or null.</summary>
    public ChatGptAccount? ChatGpt
    {
        get { lock (_lock) return Current.ChatGptAccounts.LastOrDefault(a => a.SignedIn); }
    }

    /// <summary>The account used last, signed in or not.</summary>
    public ChatGptAccount? LastChatGpt
    {
        get { lock (_lock) return Current.ChatGptAccounts.LastOrDefault(); }
    }

    public void SaveChatGpt(ChatGptAccount account)
    {
        lock (_lock)
        {
            Current.ChatGptAccounts.RemoveAll(a => a.ClientId == account.ClientId);
            // One account at a time: signing in to another signs this PC out of the first.
            foreach (var a in Current.ChatGptAccounts) ClearTokens(a);
            Current.ChatGptAccounts.Add(account);
            Save();
        }
    }

    /// <summary>Forgets the sign-in but keeps the account and its client id.</summary>
    public void SignOutChatGpt()
    {
        lock (_lock)
        {
            foreach (var a in Current.ChatGptAccounts) ClearTokens(a);
            Save();
        }
    }

    private static void ClearTokens(ChatGptAccount a)
    {
        a.AccessToken = a.RefreshToken = a.IdToken = a.Scope = "";
        a.ExpiresUtc = default;
    }

    public string HostId
    {
        get
        {
            lock (_lock)
            {
                if (Current.HostId.Length == 0)
                {
                    Current.HostId = "urn:uuid:" + Guid.NewGuid().ToString("D");
                    Save();
                }
                return Current.HostId;
            }
        }
    }

    public bool IsConnected(AiProviderKind kind) =>
        KeyFor(kind).Length > 0 || (kind == AiProviderKind.ChatGpt && ChatGpt is not null);
}
