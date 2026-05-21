using Citiizen.Api;

namespace Abyssal.SqlAdminer;

[Plugin(
    name: "SQL Adminer",
    author: "Abyssal",
    version: "1.0.2"
)]
public class SQLAdminer : Plugin
{
    private AdminerServer? _server;

    public override void OnLoad()
    {
        var cfg = LoadConfig<SqlAdminerConfig>();

        if (!cfg.Enabled)
        {
            Server.Log.Info("[SQLAdminer] disabled in config.json.");
            return;
        }

        if (string.IsNullOrWhiteSpace(cfg.ConnectionString))
        {
            Server.Log.Warn("[SQLAdminer] connectionString is empty in config.json — set it and reload.");
            return;
        }

        try
        {
            var pg = new PgClient(cfg.ConnectionString);
            _server = new AdminerServer(pg, Server.Log, cfg.Port);
            _server.Start();
            Server.Log.Info($"[SQLAdminer] listening on http://127.0.0.1:{cfg.Port}/ new version 1.0.1");
        }
        catch (Exception ex)
        {
            Server.Log.Error($"[SQLAdminer] failed to start: {ex.GetType().Name}: {ex.Message}");
            _server = null;
        }
    }

    public override void OnUnload()
    {
        if (_server != null)
        {
            try
            {
                _server.DisposeAsync().AsTask().GetAwaiter().GetResult();
                Server.Log.Info("[SQLAdminer] stopped.");
            }
            catch (Exception ex)
            {
                Server.Log.Warn($"[SQLAdminer] stop threw: {ex.GetType().Name}: {ex.Message}");
            }
            _server = null;
        }
    }
}

/// <summary>
/// Persisted config for the SQL Adminer plugin. Lives at
/// <c>&lt;pluginsFolder&gt;/SQL Adminer/config.json</c>; auto-created on first run.
/// </summary>
public sealed class SqlAdminerConfig
{
    /// <summary>Npgsql connection string. Empty disables the plugin until you set it.</summary>
    public string ConnectionString { get; set; } = "";

    /// <summary>HTTP port for the loopback admin UI.</summary>
    public int Port { get; set; } = 8081;

    /// <summary>Master switch — set to false to temporarily disable without removing the DLL.</summary>
    public bool Enabled { get; set; } = true;
}
