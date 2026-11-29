using System.Text;


namespace DittoHopper.Core;

/// <summary>A path or prefix template that can't be resolved: an unknown token, a missing value, an unclosed brace.</summary>
public sealed class TemplateException(string message) : Exception(message);

/// <summary>What the tokens of one model stand for. <see cref="File"/> and <see cref="Name"/> may be missing.</summary>
/// <param name="File">The model's source file name without extension, or null when it has no file.</param>
/// <param name="Name">The model's name, or null or empty.</param>
/// <param name="Index">The model's index in the list, from 0.</param>
public readonly record struct TemplateValues(string? File, string? Name, int Index);

/// <summary>
/// Write Model's Path (and, from v3b, Merge's Prefix): text with tokens. <c>{File}</c> is the model's source file name
/// without extension, <c>{Name}</c> its name, <c>{Index}</c> its index from 0. Tokens ignore case; <c>{{</c> and
/// <c>}}</c> are literal braces. An unknown token is an error that names it, and so is a token with no value.
/// </summary>
public static class PathTemplate
{
    public static readonly IReadOnlyList<string> Tokens = ["File", "Name", "Index"];

    /// <summary>The template's text with each token replaced; <paramref name="safe"/> makes values safe for a file name.</summary>
    public static string Resolve(string template, TemplateValues values, bool safe = true)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < template.Length; i++)
        {
            char c = template[i];
            if (c == '{' && i + 1 < template.Length && template[i + 1] == '{') { sb.Append('{'); i++; continue; }
            if (c == '}' && i + 1 < template.Length && template[i + 1] == '}') { sb.Append('}'); i++; continue; }
            if (c == '}') throw new TemplateException($"'{template}' has a '}}' with no '{{': write }}}} for a literal brace.");
            if (c != '{') { sb.Append(c); continue; }
            int end = template.IndexOf('}', i + 1);
            if (end < 0) throw new TemplateException($"'{template}' has a '{{' with no '}}': write {{{{ for a literal brace.");
            string token = template[(i + 1)..end];
            string value = token.ToUpperInvariant() switch
            {
                "FILE" => values.File is { Length: > 0 } f ? f : throw new TemplateException($"{{File}} has no value for model {values.Index}: it has no source file."),
                "NAME" => values.Name is { Length: > 0 } n ? n : throw new TemplateException($"{{Name}} has no value for model {values.Index}: its name is empty."),
                "INDEX" => values.Index.ToString(System.Globalization.CultureInfo.InvariantCulture),
                _ => throw new TemplateException($"Unknown token {{{token}}} in '{template}': use {string.Join(", ", Tokens.Select(t => "{" + t + "}"))}."),
            };
            sb.Append(safe ? SafeName(value) : value);
            i = end;
        }
        return sb.ToString();
    }

    /// <summary>True when the text holds a token (not just literal braces).</summary>
    public static bool HasTokens(string template)
    {
        for (int i = 0; i < template.Length; i++)
        {
            if (template[i] != '{') continue;
            if (i + 1 < template.Length && template[i + 1] == '{') { i++; continue; }
            return true;
        }
        return false;
    }

    /// <summary>
    /// A token's value as one file name: <c>::</c> becomes <c>-</c> (<c>Structure::Columns</c> → <c>Structure-Columns</c>).
    /// Anything else that would make it more or less than one file name is an error naming it, never quietly replaced: a
    /// path separator or another character a file name can't hold (<c>&lt; &gt; : " / \ | ? *</c>, control characters), a
    /// dot segment (<c>.</c>, <c>..</c>), a trailing dot or space (Windows drops them, so two values would name one file),
    /// and the reserved device names (CON, NUL, COM1…).
    /// </summary>
    public static string SafeName(string value)
    {
        string name = value.Replace("::", "-");
        void Bad(string why) => throw new TemplateException($"The token value '{value}' {why}, so it can't be a file name: rename it, or use another token.");
        if (name.Trim().Length == 0) Bad("is blank");
        if (name is "." or "..") Bad("is a dot segment");
        if (name.IndexOfAny(['/', '\\']) >= 0) Bad("holds a path separator");
        if (name.Any(c => c is '<' or '>' or ':' or '"' or '|' or '?' or '*' || char.IsControl(c))) Bad("holds a character a file name can't");
        if (name.EndsWith('.') || name.EndsWith(' ')) Bad("ends with a dot or a space");
        string stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) && char.IsAsciiDigit(stem[3])))
            Bad("is a reserved device name");
        return name;
    }
}

/// <summary>
/// Resolves Write Model's Path input for a list of models: one path per model, or one template for all. Relative paths
/// resolve against the .gh file's folder, which is an error while the .gh file is unsaved. Two models that resolve to one
/// path (ignoring case) are an error, and so is a path count other than 1 or the number of models.
/// </summary>
public static class WritePaths
{
    /// <param name="paths">The Path input's items.</param>
    /// <param name="models">The tokens' values, one per model.</param>
    /// <param name="ghFolder">The .gh file's folder; null while it is unsaved.</param>
    public static IReadOnlyList<string> Resolve(IReadOnlyList<string> paths, IReadOnlyList<TemplateValues> models, string? ghFolder)
    {
        if (models.Count == 0) return [];
        if (paths.Count == 0) throw new TemplateException("Give Path: one .3dm path per model, or one template such as out/{Name}.3dm.");
        if (paths.Count != 1 && paths.Count != models.Count)
            throw new TemplateException($"Path has {paths.Count} items for {models.Count} models: give one per model, or one template for all.");
        var resolved = new List<string>(models.Count);
        for (int i = 0; i < models.Count; i++)
        {
            string template = Clean(paths[paths.Count == 1 ? 0 : i]);
            if (template.Length == 0) throw new TemplateException($"Path item {(paths.Count == 1 ? 0 : i)} is empty.");
            if (paths.Count == 1 && models.Count > 1 && !PathTemplate.HasTokens(template))
                throw new TemplateException($"One path for {models.Count} models would write them all to one file: use a token, e.g. out/{{Name}}.3dm.");
            resolved.Add(Full(PathTemplate.Resolve(template, models[i]), ghFolder));
        }
        // Compared by file identity: two spellings of one file (an 8.3 name, a link, a share of the same disk) are one target.
        var clash = resolved.Select((p, i) => (p, i)).GroupBy(x => PathIdentity.Of(x.p)).FirstOrDefault(g => g.Count() > 1);
        if (clash is not null)
            throw new TemplateException($"Models {string.Join(" and ", clash.Select(x => x.i))} would both be written to {clash.First().p}.");
        return resolved;
    }

    /// <summary>Strips blanks and the quotes Explorer's "Copy as path" adds.</summary>
    public static string Clean(string path) => path.Trim().Trim('"').Trim();

    /// <summary>
    /// The target as Windows names it (<see cref="PathIdentity.Canonical"/>): a relative path against the .gh file's folder;
    /// a partly qualified one (<c>C:file.3dm</c>, relative to a drive's current folder, or <c>\file.3dm</c>, rooted without a
    /// drive) is an error, since what it names depends on state outside the definition, and so is a path Windows would
    /// quietly rewrite (<see cref="PathIdentity.Invalid"/>). Adds .3dm when there is no extension.
    /// </summary>
    public static string Full(string path, string? ghFolder)
    {
        path = Clean(path);
        if (PathIdentity.Invalid(path) is { } invalid) throw new TemplateException(invalid + ".");
        if (Path.IsPathRooted(path) && !Path.IsPathFullyQualified(path))
            throw new TemplateException($"'{path}' is only partly qualified (a drive without a folder, or a folder without a drive): give a full path, or one relative to this Grasshopper file.");
        if (!Path.IsPathRooted(path))
        {
            if (ghFolder is null)
                throw new TemplateException($"'{path}' is relative, and this Grasshopper file isn't saved yet: save it, or give a full path.");
            path = Path.Combine(ghFolder, path);
        }
        try
        {
            path = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new TemplateException($"'{path}' is not a valid path: {ex.Message}");
        }
        if (Path.GetExtension(path).Length == 0) path += ".3dm";
        else if (!Path.GetExtension(path).Equals(".3dm", StringComparison.OrdinalIgnoreCase))
            throw new TemplateException($"'{Path.GetFileName(path)}' is not a .3dm file name.");
        return PathIdentity.Canonical(path);
    }
}
