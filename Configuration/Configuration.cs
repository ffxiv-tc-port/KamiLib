using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dalamud.Plugin;
using Dalamud.Utility;
using KamiLib.Classes;

namespace KamiLib.Configuration;

public static class Configuration {
    public static readonly JsonSerializerOptions SerializerOptions = new() {
        WriteIndented = true,
        IncludeFields = true,
    };

    // 每次登入都整批重讀角色設定檔：讀過的內容記在記憶體裡，檔案的修改時間與大小都沒變才沿用，
    // 所以外部改檔、複製設定也會照常讀到新內容。經 SaveFile 寫入時當場換成寫進去的內容。
    private readonly record struct CachedFileText(DateTime LastWriteTimeUtc, long Length, string Text);

    private static readonly ConcurrentDictionary<string, CachedFileText> FileTextCache = new(StringComparer.OrdinalIgnoreCase);
    
    /// <summary>
    /// Load a configuration file for a specific character.
    /// </summary>
    /// <param name="pluginInterface">Dalamud Plugin Interface used to find the correct directory.</param>
    /// <param name="contentId">ContentId of the desired character file.</param>
    /// <param name="fileName">Specific name of the file you wish to load.</param>
    /// <param name="createFunc">A function to create that file if loading fails.</param>
    /// <typeparam name="T">Type of file to load, needed for serialization.</typeparam>
    /// <returns>Either a loaded config file, or a new'd file of type T.</returns>
    public static T LoadCharacterFile<T>(this IDalamudPluginInterface pluginInterface, ulong contentId, string fileName, Func<T> createFunc) where T : new() {
        // 檔案在＝角色目錄一定在：先直接看檔（查一次磁碟），只有檔案不在時才走會建目錄的路徑。
        var direct = new FileInfo(Path.Combine(GetConfigRoot(pluginInterface), contentId.ToString(), fileName));
        return direct.Exists
            ? LoadFile(pluginInterface, direct, direct.FullName, createFunc)
            : LoadFile(pluginInterface, pluginInterface.GetCharacterFileInfo(contentId, fileName).FullName, createFunc);
    }

    /// <summary>
    /// Load a configuration file from the plugin specific config directory.
    /// </summary>
    /// <param name="pluginInterface">Dalamud Plugin Interface used to find the correct directory.</param>
    /// <param name="fileName">Specific name of the file you wish you load.</param>
    /// <param name="createFunc">A function to create the file if loading fails.</param>
    /// <typeparam name="T">Type of file to load, needed for serialization.</typeparam>
    /// <returns>Either a loaded config file, or a new'd file of type T.</returns>
    public static T LoadConfigFile<T>(this IDalamudPluginInterface pluginInterface, string fileName, Func<T> createFunc) where T : new() 
        => LoadFile(pluginInterface, Path.Combine(pluginInterface.ConfigDirectory.FullName, fileName), createFunc);

    /// <summary>
    /// Save a configuration file for a specific character.
    /// </summary>
    /// <param name="pluginInterface">Dalamud Plugin Interface used to find the correct directory.</param>
    /// <param name="contentId">ContentId of the desired character file.</param>
    /// <param name="fileName">Specific name of the file you wish to save.</param>
    /// <param name="file">The object to write to a file.</param>
    /// <typeparam name="T">Type of file to load, needed for serialization.</typeparam>
    public static void SaveCharacterFile<T>(this IDalamudPluginInterface pluginInterface, ulong contentId, string fileName, T file) 
        => SaveFile(pluginInterface, pluginInterface.GetCharacterFileInfo(contentId, fileName).FullName, file);

    /// <summary>
    /// Save a configuration file to the plugin specific config directory.
    /// </summary>
    /// <param name="pluginInterface">Dalamud Plugin Interface used to find the correct directory.</param>
    /// <param name="fileName">Specific name of the file you wish to save.</param>
    /// <param name="file">The object to write to a file.</param>
    /// <typeparam name="T">Type of file to load, needed for serialization.</typeparam>
    public static void SaveConfigFile<T>(this IDalamudPluginInterface pluginInterface, string fileName, T file)
        => SaveFile(pluginInterface, Path.Combine(pluginInterface.GetPluginConfigDirectory(), fileName), file);

    private static T LoadFile<T>(IDalamudPluginInterface pluginInterface, string filePath, Func<T> createFunc) where T : new()
        => LoadFile(pluginInterface, new FileInfo(filePath), filePath, createFunc);

    private static T LoadFile<T>(IDalamudPluginInterface pluginInterface, FileInfo fileInfo, string filePath, Func<T> createFunc) where T : new() {
        if (fileInfo is { Exists: true }) {
            try {
                var fileText = ReadFileText(fileInfo);
                var dataObject = JsonSerializer.Deserialize<T>(fileText, SerializerOptions);

                // If deserialize result is null, create a new instance instead and save it.
                if (dataObject is null) {
                    BackupBadFile(pluginInterface, filePath);
                    dataObject = createFunc();
                    SaveFile(pluginInterface, filePath, dataObject);
                }
                
                return dataObject;
            }
            catch (Exception e) {
                // If there is any kind of error loading the file, generate a new one instead and save it.
                var localLog = pluginInterface.Create<LogWrapper>();
                localLog?.Log.Error(e, $"Error trying to load file {filePath}, creating a new one instead.");
                
                BackupBadFile(pluginInterface, filePath);
                var replacement = createFunc();
                SaveFile(pluginInterface, filePath, replacement);
                return replacement;
            }
        }

        var newFile = createFunc();
        SaveFile(pluginInterface, filePath, newFile);
        
        return newFile;
    }

    private static readonly ConcurrentDictionary<string, byte> BackupOwed = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 讀不懂的檔在被預設值覆寫之前另存成 <c>&lt;原檔名&gt;.bad-&lt;時間戳&gt;</c>，使用者的設定／進度還救得回來。
    /// 備份失敗照樣回預設、插件照常載入，但記在 <see cref="BackupOwed"/>：SaveFile 寫入前再試一次，不成就不覆寫。
    /// </summary>
    private static void BackupBadFile(IDalamudPluginInterface pluginInterface, string filePath) {
        var localLog = pluginInterface.Create<LogWrapper>();

        try {
            var backupPath = $"{filePath}.bad-{DateTime.Now:yyyyMMdd-HHmmss}";
            File.Copy(filePath, backupPath, overwrite: false);
            BackupOwed.TryRemove(filePath, out _);
            localLog?.Log.Information($"讀不懂的設定檔已另存為 {backupPath}，原檔將以預設值重建。");
        }
        catch (Exception e) {
            BackupOwed[filePath] = 0;
            localLog?.Log.Error(e, $"Error trying to back up unreadable file {filePath}, it will not be overwritten until a backup succeeds.");
        }
    }

    private static void SaveFile<T>(IDalamudPluginInterface pluginInterface, string filePath, T file) {
        try {
            var fileText = JsonSerializer.Serialize(file, file!.GetType(), SerializerOptions);

            // 與 WriteAllTextSafe(path, text) 寫出的位元組相同（UTF-8、無 BOM）。
            // 內容沒變就不寫：WriteAllBytesSafe 每次都刷進磁碟，登入時整批存檔會卡住框架執行緒。
            var fileBytes = Encoding.UTF8.GetBytes(fileText);
            if (!FileContentEquals(filePath, fileBytes)) {
                if (BackupOwed.ContainsKey(filePath) && File.Exists(filePath)) {
                    BackupBadFile(pluginInterface, filePath);
                    if (BackupOwed.ContainsKey(filePath)) return;
                }

                FilesystemUtil.WriteAllBytesSafe(filePath, fileBytes);
            }

            RememberWrittenFile(filePath, fileText);
        }
        catch (Exception e) {
            ForgetCachedFile(filePath);
            var localLog = pluginInterface.Create<LogWrapper>();
            localLog?.Log.Error(e, $"Error trying to save file {filePath}");
        }
    }

    /// <summary>磁碟上的檔與 <paramref name="bytes"/> 逐位元組相同才回 true；檔案不存在、長度不同或讀檔失敗一律回 false（照常寫）。</summary>
    private static bool FileContentEquals(string filePath, byte[] bytes) {
        try {
            var fileInfo = new FileInfo(filePath);
            if (!fileInfo.Exists || fileInfo.Length != bytes.Length) return false;

            return File.ReadAllBytes(fileInfo.FullName).AsSpan().SequenceEqual(bytes);
        }
        catch (Exception) {
            return false;
        }
    }

    /// <param name="fileInfo">剛判過 Exists 的 FileInfo：修改時間與大小沿用那一次查詢，不再多問一次檔案系統。</param>
    private static string ReadFileText(FileInfo fileInfo) {
        var lastWrite = fileInfo.LastWriteTimeUtc;
        var length = fileInfo.Length;

        if (FileTextCache.TryGetValue(fileInfo.FullName, out var cached) && cached.LastWriteTimeUtc == lastWrite && cached.Length == length) {
            return cached.Text;
        }

        var text = File.ReadAllText(fileInfo.FullName);
        FileTextCache[fileInfo.FullName] = new CachedFileText(lastWrite, length, text);
        return text;
    }

    private static void RememberWrittenFile(string filePath, string text) {
        var fileInfo = new FileInfo(filePath);
        if (fileInfo.Exists) {
            FileTextCache[fileInfo.FullName] = new CachedFileText(fileInfo.LastWriteTimeUtc, fileInfo.Length, text);
        }
        else {
            FileTextCache.TryRemove(fileInfo.FullName, out _);
        }
    }

    /// <summary>不經 SaveFile 改動角色檔的地方（例如複製設定）改完要呼叫。</summary>
    internal static void ForgetCachedFile(string filePath)
        => FileTextCache.TryRemove(Path.GetFullPath(filePath), out _);

    // 設定根目錄的路徑在插件生命週期內不變；Dalamud 的 ConfigDirectory 每次都 new 一份並查一次磁碟。
    private static readonly ConditionalWeakTable<IDalamudPluginInterface, string> ConfigRootCache = new();

    private static string GetConfigRoot(IDalamudPluginInterface pluginInterface)
        => ConfigRootCache.GetValue(pluginInterface, static pi => pi.ConfigDirectory.FullName);

    internal static DirectoryInfo GetCharacterDirectoryInfo(this IDalamudPluginInterface pluginInterface, ulong contentId) {
        var path = Path.Combine(GetConfigRoot(pluginInterface), contentId.ToString());

        // CreateDirectory 對已存在的目錄只查一次磁碟，被刪掉時連上層一起補建（與原本先 Exists 再 Create 等價）。
        return contentId is not 0 ? Directory.CreateDirectory(path) : new DirectoryInfo(path);
    }

    public static FileInfo GetCharacterFileInfo(this IDalamudPluginInterface pluginInterface, ulong contentId, string fileName) 
        => new(Path.Combine(pluginInterface.GetCharacterDirectoryInfo(contentId).FullName, fileName));

    internal static IEnumerable<CharacterConfiguration> GetAllCharacterConfigurations(this IDalamudPluginInterface pluginInterface) 
        => pluginInterface.GetAllCharacterContentIds().Select(pluginInterface.LoadCharacterConfiguration);

    /// <remarks>
    /// 這裡以<b>基底型別</b>讀插件衍生型別存的檔：讀不懂時不可以走 <see cref="LoadFile{T}"/> 的「以預設值覆寫」，
    /// 那會抹掉衍生欄位。改成只在記憶體裡給一份佔位設定（標 <see cref="CharacterConfiguration.ReadFailed"/>，不會被寫回），
    /// 檔案留給插件自己在該角色登入時處理。
    /// </remarks>
    private static CharacterConfiguration LoadCharacterConfiguration(this IDalamudPluginInterface pluginInterface, ulong contentId) {
        var fileInfo = pluginInterface.GetCharacterFileInfo(contentId, "System.config.json");
        if (fileInfo.Exists && !TryReadCharacterConfiguration(pluginInterface, fileInfo)) {
            var placeholder = CreateNewCharacterConfig(contentId);
            placeholder.ReadFailed = true;
            return placeholder;
        }

        var loadedConfiguration = pluginInterface.LoadCharacterFile(contentId, "System.config.json", () => CreateNewCharacterConfig(contentId));
        if (loadedConfiguration is { Version: not 2, ContentId: 0 }) {
            loadedConfiguration.Version = 2;
            loadedConfiguration.ContentId = contentId;
            pluginInterface.SaveCharacterConfiguration(loadedConfiguration);
        }

        return loadedConfiguration;
    }
    
    /// <summary>
    /// 把 <see cref="CharacterConfiguration"/> 自己的欄位寫進該角色的 System.config.json，檔案裡其他的鍵原樣保留。
    /// </summary>
    /// <remarks>
    /// 那個檔是插件以自己的衍生型別（例如 DailyDuty／SortaKinda 的 SystemConfig）存的，
    /// 以基底型別整份寫回會丟掉衍生欄位。檔案不存在或不是 JSON 物件時才整份寫；讀檔失敗就不寫。
    /// </remarks>
    internal static void SaveCharacterConfiguration(this IDalamudPluginInterface pluginInterface, CharacterConfiguration configuration) {
        if (configuration.ReadFailed) return;

        var filePath = pluginInterface.GetCharacterFileInfo(configuration.ContentId, "System.config.json").FullName;

        JsonObject? existing;
        try {
            existing = File.Exists(filePath) ? JsonNode.Parse(File.ReadAllText(filePath)) as JsonObject : null;
        }
        catch (JsonException) {
            existing = null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            var localLog = pluginInterface.Create<LogWrapper>();
            localLog?.Log.Error(e, $"Error trying to read file {filePath}, leaving it unchanged.");
            return;
        }

        if (existing is null) {
            if (File.Exists(filePath)) BackupBadFile(pluginInterface, filePath);
            SaveFile(pluginInterface, filePath, configuration);
            return;
        }

        var baseFields = JsonSerializer.SerializeToNode(configuration, typeof(CharacterConfiguration), SerializerOptions)!.AsObject();
        foreach (var (key, value) in baseFields) {
            existing[key] = value?.DeepClone();
        }

        SaveFile(pluginInterface, filePath, existing);
    }

    private static bool TryReadCharacterConfiguration(IDalamudPluginInterface pluginInterface, FileInfo fileInfo) {
        try {
            if (JsonSerializer.Deserialize<CharacterConfiguration>(ReadFileText(fileInfo), SerializerOptions) is not null) return true;
        }
        catch (Exception e) {
            var localLog = pluginInterface.Create<LogWrapper>();
            localLog?.Log.Error(e, $"Error trying to read {fileInfo.FullName} for the character list; leaving the file unchanged.");
            return false;
        }

        var log = pluginInterface.Create<LogWrapper>();
        log?.Log.Error($"{fileInfo.FullName} is null; leaving the file unchanged for the character list.");
        return false;
    }

    private static IEnumerable<ulong> GetAllCharacterContentIds(this IDalamudPluginInterface pluginInterface) {
        if (pluginInterface.ConfigDirectory is { Exists: true } directoryInfo) {
            foreach (var directory in directoryInfo.EnumerateDirectories()) {
                if (ulong.TryParse(directory.Name, out var contentId)) {
                    yield return contentId;
                }
            }
        }
    }

    private static CharacterConfiguration CreateNewCharacterConfig(ulong contentId) 
        => new() {
            CharacterName = "未知角色",
            ContentId = contentId,
            Version = 2,
            CharacterWorld = "未知 World",
        };
}