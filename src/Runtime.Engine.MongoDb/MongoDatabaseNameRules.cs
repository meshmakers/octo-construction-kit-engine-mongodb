using System.Text;

namespace Meshmakers.Octo.Runtime.Engine.MongoDb;

/// <summary>
///     The database naming rules of MongoDB (server 8.0, driver 3.x): a name is not empty, has fewer than 64 bytes
///     (UTF-8) and contains none of <c>/\. "$*&lt;&gt;:|?</c> and no NUL. The Windows-only characters are refused on
///     every host so that a name stays valid wherever the server runs. Control characters are refused too: no tenant
///     database can be created with one, so a name that has one never names a tenant database.
/// </summary>
/// <remarks>
///     Checked without any call to the server. Opening a database under a name the server refuses is not harmless:
///     in AB#10583 such a name made mongod abort the open transactions of other sessions.
/// </remarks>
internal static class MongoDatabaseNameRules
{
    /// <summary>MongoDB rejects database names of 64 bytes or more.</summary>
    public const int MaxByteLength = 63;

    /// <summary>Characters MongoDB does not accept in a database name (NUL included).</summary>
    public static readonly char[] InvalidCharacters =
        ['/', '\\', '.', ' ', '"', '$', '*', '<', '>', ':', '|', '?', '\0'];

    /// <summary>
    ///     True when <paramref name="databaseName" /> is a name MongoDB accepts; otherwise false and
    ///     <paramref name="reason" /> says why, without quoting the name.
    /// </summary>
    public static bool TryValidate(string? databaseName, out string? reason)
    {
        if (string.IsNullOrEmpty(databaseName))
        {
            reason = "the name is empty";
            return false;
        }

        foreach (var c in databaseName)
        {
            if (c == '\0')
            {
                reason = "the name contains a NUL character";
                return false;
            }

            if (Array.IndexOf(InvalidCharacters, c) >= 0)
            {
                reason = $"the name contains the character '{c}'";
                return false;
            }

            if (char.IsControl(c))
            {
                reason = $"the name contains the control character U+{(int)c:X4}";
                return false;
            }
        }

        var byteLength = Encoding.UTF8.GetByteCount(databaseName);
        if (byteLength > MaxByteLength)
        {
            reason = $"the name is {byteLength} bytes long, at most {MaxByteLength} are allowed";
            return false;
        }

        reason = null;
        return true;
    }
}
