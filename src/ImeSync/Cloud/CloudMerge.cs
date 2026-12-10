using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace ImeSync;

internal static class CloudMerge
{
    public static IReadOnlyDictionary<Guid, IReadOnlyList<CloudOperation>> Heads(IEnumerable<CloudOperation> operations)
    {
        var indexed = new Dictionary<Guid, CloudOperation>();
        foreach (var operation in operations)
        {
            Validate(operation);
            if (!indexed.TryAdd(operation.Id, operation))
            {
                var prior = indexed[operation.Id];
                if (prior.WordId != operation.WordId || prior.Word != operation.Word ||
                    !prior.Parents.AsSpan().SequenceEqual(operation.Parents))
                {
                    throw new InvalidDataException("同じ操作IDの変更履歴に異なる内容があります。");
                }
            }
        }

        var children = new Dictionary<Guid, List<Guid>>();
        var remainingParents = new Dictionary<Guid, int>(indexed.Count);
        var ready = new Queue<Guid>();
        foreach (var operation in indexed.Values)
        {
            remainingParents.Add(operation.Id, operation.Parents.Length);
            if (operation.Parents.Length == 0)
            {
                ready.Enqueue(operation.Id);
            }
            foreach (var parentId in operation.Parents)
            {
                if (!indexed.TryGetValue(parentId, out var parent))
                {
                    throw new InvalidDataException("辞書の変更履歴がまだ揃っていません。次の同期で再試行します。");
                }
                if (parent.WordId != operation.WordId)
                {
                    throw new InvalidDataException("変更履歴が別の単語を前の版として参照しています。");
                }
                if (!children.TryGetValue(parentId, out var next))
                {
                    children.Add(parentId, next = []);
                }
                next.Add(operation.Id);
            }
        }

        var visited = 0;
        while (ready.TryDequeue(out var current))
        {
            visited++;
            if (children.TryGetValue(current, out var next))
            {
                foreach (var child in next)
                {
                    if (--remainingParents[child] == 0)
                    {
                        ready.Enqueue(child);
                    }
                }
            }
        }
        if (visited != indexed.Count)
        {
            throw new InvalidDataException("辞書の変更履歴が前の版を循環して参照しています。");
        }

        return indexed.Values.Where(operation => !children.ContainsKey(operation.Id))
            .OrderBy(operation => operation.WordId)
            .ThenBy(operation => operation.Id)
            .GroupBy(operation => operation.WordId)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<CloudOperation>)group.ToArray());
    }

    public static Guid InitialWordId(CloudWord word)
    {
        ValidateWord(word);
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, new UTF8Encoding(false, true), leaveOpen: true);
        writer.Write("ImeSync word identity v1");
        writer.Write(word.Reading);
        writer.Write(word.Surface);
        writer.Write(word.Part);
        writer.Write(word.Variant);
        writer.Flush();

        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length), hash);
        hash[6] = (byte)((hash[6] & 0x0f) | 0x80);
        hash[8] = (byte)((hash[8] & 0x3f) | 0x80);
        return new Guid(hash[..16], bigEndian: true);
    }

    private static void Validate(CloudOperation? operation)
    {
        if (operation is null || operation.Id == Guid.Empty || operation.WordId == Guid.Empty || operation.Parents is null)
        {
            throw new InvalidDataException("辞書の変更履歴に無効な操作または単語IDがあります。");
        }
        if (operation.Parents.AsSpan().Contains(Guid.Empty) ||
            (operation.Parents.Length > 1 && operation.Parents.Distinct().Count() != operation.Parents.Length))
        {
            throw new InvalidDataException("辞書の変更履歴に無効または重複した前の版があります。");
        }
        if (operation.Word is { } word)
        {
            ValidateWord(word);
        }
    }

    private static void ValidateWord(CloudWord? word)
    {
        if (word is null || string.IsNullOrEmpty(word.Reading) || string.IsNullOrEmpty(word.Surface) ||
            string.IsNullOrEmpty(word.Part) || word.Comment is null || word.Variant is null)
        {
            throw new InvalidDataException("辞書の変更履歴に必要な単語の項目が欠けています。");
        }
    }
}
