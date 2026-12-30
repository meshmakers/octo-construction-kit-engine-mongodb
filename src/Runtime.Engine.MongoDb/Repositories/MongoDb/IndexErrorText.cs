namespace Meshmakers.Octo.Runtime.Engine.MongoDb.Repositories.MongoDb;

/// <summary>
///     Removes entity values from the error text of a failed index build before it leaves the engine.
/// </summary>
/// <remarks>
///     MongoDB names the value that broke the build: <c>E11000 duplicate key error collection: db.c index: i dup key:
///     { ckTypeId: "M/T", attributes.name: "value" }</c>. The value is free text of an entity: it can hold quotes, braces
///     and line breaks, nested documents for a compound or a record key, and the server may cut it. Its end therefore
///     cannot be found safely, and everything from the start of the first value on is removed, not only the value. What
///     stays names the error, the collection and the index.
/// </remarks>
internal static class IndexErrorText
{
    /// <summary>Stands for the removed part of the text.</summary>
    internal const string Removed = "(value removed)";

    /// <summary>
    ///     Where a value starts: the key of a duplicate, a value of the text index language field, and any rendered
    ///     document (a key, or the entity itself).
    /// </summary>
    private static readonly string[] ValueStarts = ["dup key:", "language override unsupported:", "{"];

    /// <summary>The text up to the first entity value; null and a text without a value are returned as they are.</summary>
    internal static string? WithoutValues(string? errorText)
    {
        if (errorText == null)
        {
            return null;
        }

        var cut = -1;
        foreach (var start in ValueStarts)
        {
            var position = errorText.IndexOf(start, StringComparison.OrdinalIgnoreCase);
            if (position < 0)
            {
                continue;
            }

            // A named start stays readable, a document is removed with its brace.
            var end = start == "{" ? position : position + start.Length;
            if (cut < 0 || end < cut)
            {
                cut = end;
            }
        }

        return cut < 0 ? errorText : $"{errorText[..cut].TrimEnd()} {Removed}".TrimStart();
    }
}
