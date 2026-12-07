using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace WGS.Services;

public enum UserRole { Admin, Viewer }

public class WgsUser
{
    public int       Id         { get; set; }
    public string    Username   { get; set; } = string.Empty;
    public UserRole  Role       { get; set; } = UserRole.Viewer;
    public string    Token      { get; set; } = string.Empty;
    public bool      IsEnabled  { get; set; } = true;
    public DateTime? LastLogin  { get; set; }

    /// <summary>Dashboard sign-in also asks for a code from an authenticator app.</summary>
    public bool      TwoFactorEnabled { get; set; }
    public string    TwoFactorLabel => TwoFactorEnabled ? "2FA on" : "2FA off";

    // Empty = unrestricted (sees/controls every server, subject to Role as before). Non-empty =
    // this user only sees and can act on these specific server IDs, regardless of Role.
    public List<string> AllowedServerIds { get; set; } = [];

    // Transient UI-only input buffers for the Settings > Users row — never persisted. Local to
    // each WgsUser instance so every row's textbox has its own state instead of all rows sharing
    // one Window-level property (which made typing in one row's field appear in every row's field).
    public string PasswordInput        { get; set; } = string.Empty;
    public string AllowedServersInput  { get; set; } = string.Empty;

    public string RoleLabel    => Role == UserRole.Admin ? "Admin" : "Viewer";
    public string StatusLabel  => IsEnabled ? "Active" : "Disabled";
    public string LastLoginText => LastLogin.HasValue
        ? LastLogin.Value.ToString("dd.MM.yyyy HH:mm")
        : "Never";
    public string AllowedServersLabel => AllowedServerIds.Count == 0 ? "All servers" : string.Join(", ", AllowedServerIds);
}

public class AuditEntry
{
    public int      Id         { get; set; }
    public string   Username   { get; set; } = string.Empty;
    public string   Action     { get; set; } = string.Empty;
    public string   Detail     { get; set; } = string.Empty;
    public DateTime Timestamp  { get; set; }
    public string   TimestampText => Timestamp.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss");
}

public enum LoginOutcome { Ok, BadCredentials, NeedCode, BadCode }

public class UserService
{
    private readonly string _connectionString;
    private bool _available = true;

    public UserService(ConfigService config)
    {
        var path = Path.Combine(config.AppDataPath, "users.db");
        _connectionString = $"Data Source={path}";
        try { EnsureSchema(); }
        catch (Exception ex) { _available = false; Debug.WriteLine($"[UserService] DB init failed: {ex.Message}"); } // #5
    }

    private SqliteConnection OpenDb()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        return conn;
    }

    private void EnsureSchema()
    {
        using var db  = OpenDb();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS users (
                id            INTEGER PRIMARY KEY AUTOINCREMENT,
                username      TEXT    NOT NULL UNIQUE,
                password_hash TEXT    NOT NULL,
                role          TEXT    NOT NULL DEFAULT 'Viewer',
                token         TEXT    NOT NULL,
                is_enabled    INTEGER NOT NULL DEFAULT 1,
                last_login    TEXT
            );
            CREATE TABLE IF NOT EXISTS audit_log (
                id        INTEGER PRIMARY KEY AUTOINCREMENT,
                username  TEXT NOT NULL,
                action    TEXT NOT NULL,
                detail    TEXT NOT NULL DEFAULT '',
                ts        TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_audit_ts ON audit_log(ts);
            """;
        cmd.ExecuteNonQuery();

        // Migration: add last_login column if missing (older schema)
        try
        {
            using var alt = db.CreateCommand();
            alt.CommandText = "ALTER TABLE users ADD COLUMN last_login TEXT";
            alt.ExecuteNonQuery();
        }
        catch { }

        // Migration: add allowed_server_ids column if missing (older schema). Empty/NULL = unrestricted.
        try
        {
            using var alt2 = db.CreateCommand();
            alt2.CommandText = "ALTER TABLE users ADD COLUMN allowed_server_ids TEXT NOT NULL DEFAULT ''";
            alt2.ExecuteNonQuery();
        }
        catch { }

        // Migration: two-factor sign-in (authenticator app). Empty secret = 2FA off. last_step stops a
        // code from being used twice.
        try
        {
            using var alt3 = db.CreateCommand();
            alt3.CommandText = "ALTER TABLE users ADD COLUMN totp_secret TEXT NOT NULL DEFAULT ''";
            alt3.ExecuteNonQuery();
        }
        catch { }
        try
        {
            using var alt4 = db.CreateCommand();
            alt4.CommandText = "ALTER TABLE users ADD COLUMN totp_last_step INTEGER NOT NULL DEFAULT 0";
            alt4.ExecuteNonQuery();
        }
        catch { }

        using var count = db.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM users";
        var n = (long)(count.ExecuteScalar() ?? 0L);
        if (n == 0)
            CreateUser("admin", "admin", UserRole.Admin);
    }

    private static List<string> ParseAllowedServerIds(string raw) =>
        raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    public List<WgsUser> GetAll()
    {
        if (!_available) return [];
        try
        {
            using var db  = OpenDb();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT id, username, role, token, is_enabled, last_login, allowed_server_ids, totp_secret FROM users ORDER BY id";
            using var r = cmd.ExecuteReader();
            var list = new List<WgsUser>();
            while (r.Read())
                list.Add(new WgsUser
                {
                    Id        = r.GetInt32(0),
                    Username  = r.GetString(1),
                    Role      = Enum.TryParse<UserRole>(r.GetString(2), out var role) ? role : UserRole.Viewer,
                    Token     = r.GetString(3),
                    IsEnabled = r.GetInt32(4) != 0,
                    LastLogin = r.IsDBNull(5) ? null : DateTime.Parse(r.GetString(5)),
                    AllowedServerIds = r.IsDBNull(6) ? [] : ParseAllowedServerIds(r.GetString(6)),
                    TwoFactorEnabled = !r.IsDBNull(7) && r.GetString(7).Length > 0,
                });
            return list;
        }
        catch { return []; }
    }

    public bool ValidateToken(string token, out WgsUser? user)
    {
        user = null;
        if (!_available || string.IsNullOrEmpty(token)) return false;
        // RecordLogin opens its own SqliteConnection — must happen only after the reader/connection
        // below are fully disposed (see ValidatePassword's comment for how this was found: nested
        // connections while a reader is still open on another connection can hang indefinitely).
        try
        {
            using (var db  = OpenDb())
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "SELECT id, username, role, token, is_enabled, last_login, allowed_server_ids, totp_secret FROM users WHERE token=$t AND is_enabled=1";
                cmd.Parameters.AddWithValue("$t", token);
                using var r = cmd.ExecuteReader();
                if (!r.Read()) return false;
                user = new WgsUser
                {
                    Id        = r.GetInt32(0),
                    Username  = r.GetString(1),
                    Role      = Enum.TryParse<UserRole>(r.GetString(2), out var role) ? role : UserRole.Viewer,
                    Token     = r.GetString(3),
                    IsEnabled = true,
                    LastLogin = r.IsDBNull(5) ? null : DateTime.Parse(r.GetString(5)),
                    AllowedServerIds = r.IsDBNull(6) ? [] : ParseAllowedServerIds(r.GetString(6)),
                    TwoFactorEnabled = !r.IsDBNull(7) && r.GetString(7).Length > 0,
                };
            }
        }
        catch { return false; }

        // The dashboard sends the token with every request (every 5 seconds while it is open), so
        // recording each one filled the audit log with "login token" rows and pushed everything else
        // out of view. A token sign-in is recorded once per hour per user instead.
        var now = DateTime.UtcNow;
        bool record;
        lock (_lastTokenRecord)
        {
            record = !_lastTokenRecord.TryGetValue(user.Id, out var last) || now - last > TimeSpan.FromHours(1);
            if (record) _lastTokenRecord[user.Id] = now;
        }
        if (record) RecordLogin(user.Id, user.Username, "token");
        return true;
    }

    private readonly Dictionary<int, DateTime> _lastTokenRecord = new();

    public bool ValidatePassword(string username, string password, out WgsUser? user)
    {
        user = null;
        if (!_available) return false;
        var found = CheckPassword(username, password, out _, out _);
        if (found == null) { WriteAudit(username, "login_fail", "bad password"); return false; }
        user = found;
        RecordLogin(user.Id, user.Username, "password");
        return true;
    }

    /// <summary>
    /// Dashboard sign-in: password, then — when the account has two-factor sign-in on — a code from
    /// the authenticator app. <paramref name="address"/> only goes into the audit log.
    /// </summary>
    public LoginOutcome Login(string username, string password, string? code, string address, out WgsUser? user,
                              bool recordLogin = true)
    {
        user = null;
        if (!_available) return LoginOutcome.BadCredentials;
        var found = CheckPassword(username, password, out var secret, out var lastStep);
        if (found == null)
        {
            WriteAudit(username, "login_fail", $"bad password from {address}");
            return LoginOutcome.BadCredentials;
        }
        if (secret.Length > 0)
        {
            if (string.IsNullOrWhiteSpace(code)) return LoginOutcome.NeedCode;
            var step = Totp.Verify(secret, code, lastStep);
            if (step == null)
            {
                WriteAudit(username, "login_fail", $"wrong 2FA code from {address}");
                return LoginOutcome.BadCode;
            }
            SaveLastStep(found.Id, step.Value);
        }
        user = found;
        if (recordLogin)
            RecordLogin(user.Id, user.Username, (secret.Length > 0 ? "password + 2FA" : "password") + $" from {address}");
        return LoginOutcome.Ok;
    }

    /// <summary>True when the password is right. Writes nothing (used to confirm account changes).</summary>
    public bool PasswordMatches(string username, string password) =>
        _available && CheckPassword(username, password, out _, out _) != null;

    // Checks a username + password without writing anything (no audit row, no last-login update).
    // The reader and connection are disposed before the caller writes: a second connection writing
    // while a read is still open on the same file can hang (found when /api/login was first wired up).
    private WgsUser? CheckPassword(string username, string password, out string totpSecret, out long totpLastStep)
    {
        totpSecret = ""; totpLastStep = 0;
        try
        {
            using var db  = OpenDb();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT id, username, role, token, is_enabled, password_hash, last_login, allowed_server_ids, totp_secret, totp_last_step FROM users WHERE username=$u AND is_enabled=1";
            cmd.Parameters.AddWithValue("$u", username);
            using var r = cmd.ExecuteReader();
            if (!r.Read() || !VerifyPassword(password, r.GetString(5))) return null;
            totpSecret   = r.IsDBNull(8) ? "" : r.GetString(8);
            totpLastStep = r.IsDBNull(9) ? 0 : r.GetInt64(9);
            return new WgsUser
            {
                Id        = r.GetInt32(0),
                Username  = r.GetString(1),
                Role      = Enum.TryParse<UserRole>(r.GetString(2), out var role) ? role : UserRole.Viewer,
                Token     = r.GetString(3),
                IsEnabled = true,
                LastLogin = r.IsDBNull(6) ? null : DateTime.Parse(r.GetString(6)),
                AllowedServerIds = r.IsDBNull(7) ? [] : ParseAllowedServerIds(r.GetString(7)),
                TwoFactorEnabled = totpSecret.Length > 0,
            };
        }
        catch (Exception ex) { Debug.WriteLine($"[UserService] CheckPassword error for '{username}': {ex.Message}"); return null; } // #5
    }

    private void SaveLastStep(int userId, long step)
    {
        try
        {
            using var db  = OpenDb();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE users SET totp_last_step=$s WHERE id=$id";
            cmd.Parameters.AddWithValue("$s",  step);
            cmd.Parameters.AddWithValue("$id", userId);
            cmd.ExecuteNonQuery();
        }
        catch { }
    }

    // ── Two-factor sign-in ────────────────────────────────────────────────────

    // Secrets handed out by BeginTwoFactorSetup and not yet confirmed with a code. Kept in memory only:
    // nothing changes for the account until the user proves their app shows the right codes.
    private readonly Dictionary<int, string> _pendingTotp = new();

    /// <summary>A new secret for the user to add to their authenticator app; confirmed with <see cref="EnableTwoFactor"/>.</summary>
    public string BeginTwoFactorSetup(int userId)
    {
        var secret = Totp.NewSecret();
        lock (_pendingTotp) _pendingTotp[userId] = secret;
        return secret;
    }

    /// <summary>Turns two-factor sign-in on when <paramref name="code"/> matches the pending secret.</summary>
    public bool EnableTwoFactor(int userId, string code, string changedBy)
    {
        string? secret;
        lock (_pendingTotp) _pendingTotp.TryGetValue(userId, out secret);
        if (secret == null) return false;
        var step = Totp.Verify(secret, code);
        if (step == null) return false;
        try
        {
            using var db  = OpenDb();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE users SET totp_secret=$s, totp_last_step=$st WHERE id=$id";
            cmd.Parameters.AddWithValue("$s",  secret);
            cmd.Parameters.AddWithValue("$st", step.Value);
            cmd.Parameters.AddWithValue("$id", userId);
            if (cmd.ExecuteNonQuery() != 1) return false;
            WriteAudit(changedBy, "2fa_on", $"user={GetUsername(userId)}", db);
        }
        catch { return false; }
        lock (_pendingTotp) _pendingTotp.Remove(userId);
        return true;
    }

    /// <summary>Turns two-factor sign-in off (the user lost their phone, or asked for it in the dashboard).</summary>
    public void DisableTwoFactor(int userId, string changedBy)
    {
        if (!_available) return;
        try
        {
            using var db  = OpenDb();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE users SET totp_secret='', totp_last_step=0 WHERE id=$id";
            cmd.Parameters.AddWithValue("$id", userId);
            cmd.ExecuteNonQuery();
            WriteAudit(changedBy, "2fa_off", $"user={GetUsername(userId)}", db);
        }
        catch { }
    }

    private void RecordLogin(int userId, string username, string method)
    {
        try
        {
            using var db = OpenDb();
            using var upd = db.CreateCommand();
            upd.CommandText = "UPDATE users SET last_login=$t WHERE id=$id";
            upd.Parameters.AddWithValue("$t",  DateTime.UtcNow.ToString("o"));
            upd.Parameters.AddWithValue("$id", userId);
            upd.ExecuteNonQuery();
            WriteAudit(username, "login", method, db);
        }
        catch { }
    }

    public void CreateUser(string username, string password, UserRole role)
    {
        if (!_available) return;
        try
        {
            using var db  = OpenDb();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "INSERT INTO users (username, password_hash, role, token) VALUES ($u, $h, $r, $t)";
            cmd.Parameters.AddWithValue("$u", username);
            cmd.Parameters.AddWithValue("$h", HashPassword(password));
            cmd.Parameters.AddWithValue("$r", role.ToString());
            cmd.Parameters.AddWithValue("$t", Guid.NewGuid().ToString("N"));
            cmd.ExecuteNonQuery();
            WriteAudit("system", "create_user", $"user={username} role={role}", db);
        }
        catch { }
    }

    public void ChangePassword(int userId, string newPassword, string changedBy = "")
    {
        if (!_available) return;
        try
        {
            var username = GetUsername(userId);
            using var db  = OpenDb();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE users SET password_hash=$h WHERE id=$id";
            cmd.Parameters.AddWithValue("$h",  HashPassword(newPassword));
            cmd.Parameters.AddWithValue("$id", userId);
            cmd.ExecuteNonQuery();
            WriteAudit(changedBy.Length > 0 ? changedBy : username, "change_password", $"user={username}", db);
        }
        catch { }
    }

    public void ChangeRole(int userId, UserRole newRole, string changedBy = "")
    {
        if (!_available) return;
        try
        {
            var username = GetUsername(userId);
            using var db  = OpenDb();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE users SET role=$r WHERE id=$id";
            cmd.Parameters.AddWithValue("$r",  newRole.ToString());
            cmd.Parameters.AddWithValue("$id", userId);
            cmd.ExecuteNonQuery();
            WriteAudit(changedBy.Length > 0 ? changedBy : username, "change_role",
                $"user={username} new_role={newRole}", db);
        }
        catch { }
    }

    public void SetAllowedServers(int userId, IEnumerable<string> serverIds, string changedBy = "")
    {
        if (!_available) return;
        try
        {
            var username = GetUsername(userId);
            var csv = string.Join(",", serverIds.Where(s => !string.IsNullOrWhiteSpace(s)));
            using var db  = OpenDb();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE users SET allowed_server_ids=$a WHERE id=$id";
            cmd.Parameters.AddWithValue("$a",  csv);
            cmd.Parameters.AddWithValue("$id", userId);
            cmd.ExecuteNonQuery();
            WriteAudit(changedBy.Length > 0 ? changedBy : username, "set_allowed_servers",
                $"user={username} servers={(csv.Length > 0 ? csv : "(all)")}", db);
        }
        catch { }
    }

    public void RegenerateToken(int userId, string changedBy = "")
    {
        if (!_available) return;
        try
        {
            var username = GetUsername(userId);
            using var db  = OpenDb();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE users SET token=$t WHERE id=$id";
            cmd.Parameters.AddWithValue("$t",  Guid.NewGuid().ToString("N"));
            cmd.Parameters.AddWithValue("$id", userId);
            cmd.ExecuteNonQuery();
            WriteAudit(changedBy.Length > 0 ? changedBy : username, "regen_token", $"user={username}", db);
        }
        catch { }
    }

    public void SetEnabled(int userId, bool enabled, string changedBy = "")
    {
        if (!_available) return;
        try
        {
            var username = GetUsername(userId);
            using var db  = OpenDb();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE users SET is_enabled=$e WHERE id=$id";
            cmd.Parameters.AddWithValue("$e",  enabled ? 1 : 0);
            cmd.Parameters.AddWithValue("$id", userId);
            cmd.ExecuteNonQuery();
            WriteAudit(changedBy.Length > 0 ? changedBy : "admin",
                enabled ? "enable_user" : "disable_user", $"user={username}", db);
        }
        catch { }
    }

    public void DeleteUser(int userId, string deletedBy = "")
    {
        if (!_available) return;
        try
        {
            var username = GetUsername(userId);
            using var db  = OpenDb();
            WriteAudit(deletedBy.Length > 0 ? deletedBy : "admin", "delete_user", $"user={username}", db);
            using var cmd = db.CreateCommand();
            cmd.CommandText = "DELETE FROM users WHERE id=$id";
            cmd.Parameters.AddWithValue("$id", userId);
            cmd.ExecuteNonQuery();
        }
        catch { }
    }

    /// <summary>Returns true when the built-in admin account still has the default "admin" password.</summary>
    // Checks without writing: the Settings page runs this on every WGS start, and it used to add a
    // "login" or "login_fail" row to the audit log each time.
    public bool IsAdminPasswordDefault() => _available && CheckPassword("admin", "admin", out _, out _) != null;

    // ── Audit log ─────────────────────────────────────────────────────────────

    public List<AuditEntry> GetAuditLog(int limit = 100)
    {
        if (!_available) return [];
        try
        {
            using var db  = OpenDb();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT id, username, action, detail, ts FROM audit_log ORDER BY id DESC LIMIT $l";
            cmd.Parameters.AddWithValue("$l", limit);
            var list = new List<AuditEntry>();
            using var r = cmd.ExecuteReader();
            while (r.Read())
                list.Add(new AuditEntry
                {
                    Id        = r.GetInt32(0),
                    Username  = r.GetString(1),
                    Action    = r.GetString(2),
                    Detail    = r.GetString(3),
                    Timestamp = DateTime.Parse(r.GetString(4)),
                });
            return list;
        }
        catch { return []; }
    }

    public void ClearAuditLog(string clearedBy = "")
    {
        if (!_available) return;
        try
        {
            using var db  = OpenDb();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "DELETE FROM audit_log";
            cmd.ExecuteNonQuery();
            // Deliberately written AFTER the delete, on the same connection (no open reader here
            // to conflict with) — this becomes the first entry of the fresh log, not a ghost of
            // the one just wiped.
            WriteAudit(clearedBy.Length > 0 ? clearedBy : "admin", "clear_audit_log", "", db);
        }
        catch { }
    }

    // Public overload without an existing connection
    public void WriteAudit(string username, string action, string detail = "")
    {
        if (!_available) return;
        try
        {
            using var db = OpenDb();
            WriteAudit(username, action, detail, db);
        }
        catch { }
    }

    private static void WriteAudit(string username, string action, string detail, SqliteConnection db)
    {
        try
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "INSERT INTO audit_log (username, action, detail, ts) VALUES ($u,$a,$d,$t)";
            cmd.Parameters.AddWithValue("$u", username);
            cmd.Parameters.AddWithValue("$a", action);
            cmd.Parameters.AddWithValue("$d", detail);
            cmd.Parameters.AddWithValue("$t", DateTime.UtcNow.ToString("o"));
            cmd.ExecuteNonQuery();
        }
        catch { }
    }

    private string GetUsername(int userId)
    {
        try
        {
            using var db  = OpenDb();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT username FROM users WHERE id=$id";
            cmd.Parameters.AddWithValue("$id", userId);
            return cmd.ExecuteScalar()?.ToString() ?? userId.ToString();
        }
        catch { return userId.ToString(); }
    }

    // ── Password hashing (PBKDF2-SHA256) ──────────────────────────────────────

    private static string HashPassword(string password)
    {
        var salt  = RandomNumberGenerator.GetBytes(16);
        var hash  = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password), salt,
            iterations: 100_000, HashAlgorithmName.SHA256, outputLength: 32);
        return Convert.ToBase64String(salt) + ":" + Convert.ToBase64String(hash);
    }

    private static bool VerifyPassword(string password, string storedHash)
    {
        try
        {
            var parts = storedHash.Split(':');
            if (parts.Length != 2) return false;
            var salt     = Convert.FromBase64String(parts[0]);
            var expected = Convert.FromBase64String(parts[1]);
            var actual   = Rfc2898DeriveBytes.Pbkdf2(
                Encoding.UTF8.GetBytes(password), salt,
                iterations: 100_000, HashAlgorithmName.SHA256, outputLength: 32);
            return CryptographicOperations.FixedTimeEquals(expected, actual);
        }
        catch { return false; }
    }
}
