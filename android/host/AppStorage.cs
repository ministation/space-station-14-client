using System.IO;
using Android.App;

namespace Content.Android;

/// <summary>App-private storage paths. Context.FilesDir is /data/user/0/&lt;pkg&gt;/files.</summary>
public static class AppStorage
{
    public static string FilesDir => Application.Context.FilesDir!.AbsolutePath;

    public static string NoBackupFilesDir =>
        Application.Context.NoBackupFilesDir?.AbsolutePath ?? Application.Context.CacheDir?.AbsolutePath ?? FilesDir;

    /// <summary>
    /// Контент держим вне FilesDir: движок монтирует FilesDir как /Assemblies/ и видел бы
    /// копию Content.*.dll из кеша вторым модулем.
    /// </summary>
    public static string ContentCacheDir => Path.Combine(NoBackupFilesDir, "content_cache");

    /// <summary>
    /// Скачанные версии движка: движок монтирует FilesDir как /Assemblies/, поэтому
    /// держим их в no_backup рядом с кешем контента.
    /// </summary>
    public static string EngineCacheDir => Path.Combine(NoBackupFilesDir, "engines");

    public static string LegacyContentCacheDir => Path.Combine(FilesDir, "content_cache");
}
