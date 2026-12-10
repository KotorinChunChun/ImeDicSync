using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ImeSync;

internal sealed record DictionaryExportIssue(int Entry, string Reading, string Surface, string Reason, bool Skipped)
{
    public string Action => Skipped ? "除外" : "変更して出力";
}
internal sealed record DictionaryExportPreview(DictionaryId Dictionary, string DictionaryName, ImeKind Format, string OutputPath,
    int OutputCount, int SkippedCount, IReadOnlyList<DictionaryExportIssue> Issues, string Confirmation, DateTimeOffset ExpiresAt)
{
    public bool CanSave => OutputCount > 0 || SkippedCount == 0;
}

internal sealed partial class LocalDictionaryService
{
    public Task<DictionaryExportPreview> PreviewDictionaryExportAsync(DictionaryId id, ImeKind format, string outputPath) =>
        Run(() => PrepareDictionaryExport(id, format, outputPath, DateTimeOffset.UtcNow.AddMinutes(10)).Preview);

    public Task<DictionaryExportPreview> ExportDictionaryAsync(DictionaryId id, ImeKind format, string outputPath,
        string confirmation) => Run(() =>
    {
        var now = DateTimeOffset.UtcNow;
        int separator = confirmation.LastIndexOf('.');
        if (separator < 0 || !DateTimeOffset.TryParseExact(confirmation.AsSpan(0, separator), "O", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var expiresAt) || expiresAt < now || expiresAt > now.AddMinutes(10))
        {
            throw new InvalidOperationException("書き出しの確認期限が切れました。内容を確認し直してください。");
        }

        var (preview, contents, encoding) = PrepareDictionaryExport(id, format, outputPath, expiresAt);
        if (!string.Equals(confirmation, preview.Confirmation, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("元の辞書、書き出し形式、または保存先が変わりました。内容を確認し直してください。");
        }
        if (!preview.CanSave)
        {
            throw new InvalidOperationException("この形式で書き出せる単語がありません。");
        }

        string temporary = Path.Combine(Path.GetDirectoryName(preview.OutputPath)!,
            $".imedicsync-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(encoding.GetPreamble());
                stream.Write(encoding.GetBytes(contents));
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, preview.OutputPath);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
        return preview;
    });

    private (DictionaryExportPreview Preview, string Contents, Encoding Encoding) PrepareDictionaryExport(
        DictionaryId id, ImeKind format, string outputPath, DateTimeOffset expiresAt)
    {
        string path = Path.GetFullPath(outputPath);
        if (File.Exists(path) || Directory.Exists(path))
        {
            throw new IOException("保存先にファイルまたはフォルダーが既にあります。別のファイル名を指定してください。");
        }
        if (!Directory.Exists(Path.GetDirectoryName(path)))
        {
            throw new DirectoryNotFoundException("保存先のフォルダーが見つかりません。");
        }

        var source = RequireModel(ReadLifecycleDictionaries(id.Ime), id);
        RequireCompleteDictionary(source);
        var targetParts = providers[format].GetPartsOfSpeech().ToArray();
        var partNames = targetParts.ToDictionary(part => part.Code, part => part.Name);
        var ambiguousParts = targetParts.GroupBy(part => part.Name, StringComparer.Ordinal)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        Encoding encoding = format == ImeKind.Microsoft
            ? new UnicodeEncoding(bigEndian: false, byteOrderMark: true, throwOnInvalidBytes: true)
            : new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        var contents = new StringBuilder();
        if (format == ImeKind.Microsoft) contents.Append("!Microsoft IME Dictionary Tool\r\n!Format:WORDLIST\r\n");

        var issues = new List<DictionaryExportIssue>();
        var exported = new HashSet<WordKey>();
        int skipped = 0;
        for (int index = 0; index < source.Words.Count; index++)
        {
            var word = source.Words[index];
            try
            {
                uint part = word.PartOfSpeech;
                if (id.Ime != format)
                {
                    var common = LocalSyncPlan.CommonParts.SingleOrDefault(pair =>
                        part == (id.Ime == ImeKind.Microsoft ? pair.Microsoft : pair.Google));
                    part = format == ImeKind.Microsoft ? common.Microsoft : common.Google;
                }
                if (!partNames.TryGetValue(part, out var name) || ambiguousParts.Contains(name) ||
                    id.Ime != format && part == 0 || !CanEncodeField(name, encoding))
                {
                    throw new ArgumentException("書き出し先の形式で品詞を表現できません。");
                }

                var converted = DictionaryWordFormat.ForWrite(format, word with { PartOfSpeech = part, Variant = "" });
                int limit = format == ImeKind.Microsoft ? 60 : 100;
                if (string.IsNullOrWhiteSpace(converted.Reading) || string.IsNullOrWhiteSpace(converted.Surface) ||
                    converted.Reading.Length > limit || converted.Surface.Length > limit ||
                    !CanEncodeField(converted.Reading, encoding) || !CanEncodeField(converted.Surface, encoding))
                {
                    throw new ArgumentException($"よみまたは単語に使用できない文字があるか、{limit}文字を超えています。");
                }
                if (converted.Reading[0] == (format == ImeKind.Microsoft ? '!' : '#'))
                {
                    throw new ArgumentException("よみの先頭文字が書き出し先のコメント行の記号と重なります。");
                }
                if (!exported.Add(WordKey.Of(converted)))
                {
                    throw new ArgumentException("書き出し先で同じよみ・単語・品詞になるため、先の登録を保持します。");
                }

                var changes = new List<string>();
                if (converted.Reading != word.Reading)
                {
                    changes.Add($"Microsoft IME用に幅を変換し、よみを「{converted.Reading}」として出力します。");
                }
                if (word.Variant.Length > 0)
                {
                    changes.Add("辞書固有の属性はテキスト形式で表現できないため省きます。");
                }
                int commentLimit = format == ImeKind.Microsoft ? 127 : 100;
                if (word.Comment.Length > commentLimit || !CanEncodeField(word.Comment, encoding))
                {
                    changes.Add($"コメントに使用できない文字があるか、{commentLimit}文字を超えているため省きます。");
                    converted = converted with { Comment = "" };
                }
                if (changes.Count > 0)
                {
                    issues.Add(new DictionaryExportIssue(index + 1, word.Reading, word.Surface, string.Join(" ", changes), false));
                }

                contents.Append(converted.Reading).Append('\t').Append(converted.Surface).Append('\t').Append(name);
                if (converted.Comment.Length > 0) contents.Append('\t').Append(converted.Comment);
                contents.Append("\r\n");
            }
            catch (ArgumentException error)
            {
                skipped++;
                issues.Add(new DictionaryExportIssue(index + 1, word.Reading, word.Surface, error.Message, true));
            }
        }

        string value = contents.ToString();
        string expiry = expiresAt.ToString("O", CultureInfo.InvariantCulture);
        var digest = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Path = path, ExpiresAt = expiry, Format = format, Source = source, Contents = value, Issues = issues
        }));
        var preview = new DictionaryExportPreview(id, source.Name, format, path, exported.Count, skipped,
            issues, $"{expiry}.{Convert.ToHexString(digest)}", expiresAt);
        return (preview, value, encoding);
    }

    private static bool CanEncodeField(string value, Encoding encoding)
    {
        if (value.Any(char.IsControl) || value.Contains('\uFEFF')) return false;
        try
        {
            encoding.GetByteCount(value);
            return true;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }
}
