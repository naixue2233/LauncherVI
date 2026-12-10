namespace LauncherVI.Plugins;

// 这两个接口不含任何 WinUI 类型：Mod 描述与清单引用了它们，控制台里的契约检查也要能链接。

public interface IPluginLog
{
    void Info(string message);
    void Warn(string message);
    void Error(string message, Exception? error = null);
}

/// <summary>Per-plugin key/value settings persisted next to the layout.</summary>
public interface IPluginSettings
{
    /// <summary>Returns the stored value, or the supplied default.</summary>
    string Get(string key, string defaultValue = "");

    double GetNumber(string key, double defaultValue = 0);

    bool GetFlag(string key, bool defaultValue = false);

    void Set(string key, string value);

    void SetNumber(string key, double value);

    void SetFlag(string key, bool value);

    /// <summary>Writes the settings file immediately.</summary>
    void Save();
}
