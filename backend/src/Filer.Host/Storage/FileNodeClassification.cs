namespace Filer.Host.Storage;

/// <summary>
/// Shared file extension extraction, <see cref="FileKind"/> classification, and syntax language detection
/// used across Local and NFS storage providers so UI presentation remains consistent.
/// </summary>
internal static class FileNodeClassification
{
    public static string? ExtractExtension(string fileName, string? rawExtension = null)
    {
        var ext = (rawExtension ?? Path.GetExtension(fileName)).TrimStart('.').ToLowerInvariant();
        if (string.IsNullOrEmpty(ext))
        {
            return null;
        }

        // For dotfiles like ".gitignore", Path.GetExtension returns ".gitignore"; keep it as extension so config detection works.
        return ext;
    }

    public static (FileKind Kind, string Label) ClassifyEntry(
        string name,
        bool isDirectory,
        bool isSymlink,
        bool isJunction,
        string? ext)
    {
        if (isDirectory)
        {
            if (isJunction)
            {
                return (FileKind.Folder, "目录联接");
            }

            if (isSymlink)
            {
                return (FileKind.Folder, "符号链接文件夹");
            }

            return (FileKind.Folder, "文件夹");
        }

        if (isSymlink)
        {
            return (FileKind.Symlink, "符号链接");
        }

        var lowerName = name.ToLowerInvariant();
        if (lowerName is "dockerfile" or "makefile" or "cmakelists.txt" or "rakefile" or "gemfile")
        {
            return (FileKind.Code, "源代码");
        }

        if (lowerName is "license" or "readme" or "changelog" or "notice")
        {
            return (FileKind.Document, "文稿");
        }

        return ext switch
        {
            "cs" or "csx" or "ts" or "tsx" or "js" or "jsx" or "mjs" or "cjs"
                or "py" or "go" or "rs" or "cpp" or "cc" or "cxx" or "c" or "h" or "hpp"
                or "java" or "kt" or "kts" or "swift" or "rb" or "php"
                or "sh" or "bash" or "zsh" or "ps1" or "psm1" or "bat" or "cmd"
                or "sql" or "html" or "htm" or "css" or "scss" or "less"
                or "vue" or "svelte" or "xaml" or "razor" or "csproj" or "sln" or "props" or "targets"
                => (FileKind.Code, "源代码"),
            "png" or "jpg" or "jpeg" or "gif" or "webp" or "bmp" or "svg" or "ico"
                or "heic" or "heif" or "tif" or "tiff" or "avif" or "psd" or "raw"
                => (FileKind.Image, "图像"),
            "md" or "markdown" or "txt" or "pdf" or "doc" or "docx" or "xls" or "xlsx"
                or "ppt" or "pptx" or "rtf" or "csv" or "tsv" or "odt" or "ods" or "odp" or "epub" or "log"
                => (FileKind.Document, "文稿"),
            "zip" or "rar" or "7z" or "tar" or "gz" or "tgz" or "bz2" or "xz" or "zst"
                or "cab" or "iso" or "dmg" or "msi" or "nupkg"
                => (FileKind.Archive, "归档文件"),
            "mp4" or "mkv" or "mov" or "avi" or "webm" or "wmv" or "flv" or "m4v" or "mpeg" or "mpg"
                => (FileKind.Video, "视频"),
            "mp3" or "wav" or "flac" or "aac" or "ogg" or "m4a" or "wma" or "opus" or "aiff"
                => (FileKind.Audio, "音频"),
            "json" or "jsonc" or "yaml" or "yml" or "toml" or "xml" or "ini" or "conf" or "config"
                or "cfg" or "env" or "properties" or "editorconfig" or "gitignore" or "gitattributes" or "dockerignore"
                => (FileKind.Config, "配置文件"),
            "exe" => (FileKind.Binary, "应用程序"),
            "dll" => (FileKind.Binary, "动态链接库"),
            _ => (FileKind.Binary, ext is null ? "文件" : $"{ext.ToUpperInvariant()} 文件"),
        };
    }

    public static string? DetectLanguage(string name, string? ext)
    {
        var lowerName = name.ToLowerInvariant();
        if (lowerName == "dockerfile") return "dockerfile";
        if (lowerName == "makefile") return "makefile";

        return ext switch
        {
            "cs" or "csx" => "csharp",
            "ts" or "tsx" => "typescript",
            "js" or "jsx" or "mjs" or "cjs" => "javascript",
            "py" => "python",
            "go" => "go",
            "rs" => "rust",
            "c" or "h" => "c",
            "cpp" or "cc" or "cxx" or "hpp" => "cpp",
            "java" => "java",
            "kt" or "kts" => "kotlin",
            "swift" => "swift",
            "rb" => "ruby",
            "php" => "php",
            "sh" or "bash" or "zsh" => "shell",
            "ps1" or "psm1" => "powershell",
            "bat" or "cmd" => "batch",
            "sql" => "sql",
            "html" or "htm" => "html",
            "css" => "css",
            "scss" => "scss",
            "less" => "less",
            "xml" or "xaml" or "csproj" or "props" or "targets" => "xml",
            "json" or "jsonc" => "json",
            "yaml" or "yml" => "yaml",
            "toml" => "toml",
            "ini" or "conf" or "cfg" or "env" or "properties" => "ini",
            "md" or "markdown" => "markdown",
            "txt" or "log" => "plaintext",
            _ => null,
        };
    }
}
