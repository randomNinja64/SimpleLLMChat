using System.IO;
using System.Security.Cryptography;
using System.Text;

/// <summary>
/// Where document indexes live: rag-index\&lt;md5 of the indexed folder&gt;\ under the data
/// folder (see AppPaths), shared by every mode. A folder inside the data folder is named
/// by its path relative to it, so the indexes survive the data folder being moved.
/// Shared so ModeRegistry can move or remove a mode's index with the mode.
/// </summary>
public static class RagIndexPaths
{
    public static string Root
    {
        get { return AppPaths.Combine("rag-index"); }
    }

    /// <summary>The index folder for <paramref name="indexedFolder"/> (a full path; case is ignored).</summary>
    public static string DirectoryFor(string indexedFolder)
    {
        string folder = (indexedFolder ?? string.Empty).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string dataRoot = AppPaths.DataRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (folder.StartsWith(dataRoot, System.StringComparison.OrdinalIgnoreCase))
            folder = folder.Substring(dataRoot.Length);
        return Path.Combine(Root, HashMd5Hex(folder, true));
    }

    public static string HashMd5Hex(string value, bool lowercase)
    {
        string input = value ?? string.Empty;
        if (lowercase)
            input = input.ToLowerInvariant();
        using (MD5 md5 = MD5.Create())
        {
            byte[] hash = md5.ComputeHash(Encoding.UTF8.GetBytes(input));
            StringBuilder sb = new StringBuilder(hash.Length * 2);
            for (int i = 0; i < hash.Length; i++)
                sb.Append(hash[i].ToString("x2"));
            return sb.ToString();
        }
    }
}
