using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Firefly.Companion.Memory.V4;

/// <summary>
/// Minimal BERT WordPiece tokenizer (uncased, Chinese characters split one by
/// one) matching the bge-small-zh vocab. Kept dependency-free on purpose.
/// </summary>
internal sealed class BertWordPieceTokenizer
{
    private readonly Dictionary<string, int> _vocab;
    private readonly int _unk;

    public BertWordPieceTokenizer(string vocabPath)
    {
        _vocab = new Dictionary<string, int>(StringComparer.Ordinal);
        int index = 0;
        foreach (string line in File.ReadLines(vocabPath, Encoding.UTF8))
            _vocab.TryAdd(line.TrimEnd('\r'), index++);
        ClsId = _vocab["[CLS]"];
        SepId = _vocab["[SEP]"];
        _unk = _vocab["[UNK]"];
    }

    public int ClsId { get; }
    public int SepId { get; }

    public List<int> Encode(string text, int maxLength)
    {
        List<int> ids = [ClsId];
        foreach (string word in BasicTokenize(text))
        {
            foreach (int id in WordPiece(word))
            {
                if (ids.Count >= maxLength - 1)
                    break;
                ids.Add(id);
            }
            if (ids.Count >= maxLength - 1)
                break;
        }
        ids.Add(SepId);
        return ids;
    }

    private static IEnumerable<string> BasicTokenize(string text)
    {
        StringBuilder current = new();
        string normalized = StripAccents(text.ToLowerInvariant());
        foreach (char c in normalized)
        {
            if (char.IsControl(c) && c is not '\t' and not '\n' and not '\r')
                continue;
            if (char.IsWhiteSpace(c))
            {
                if (current.Length > 0) { yield return current.ToString(); current.Clear(); }
                continue;
            }
            if (IsCjk(c) || char.IsPunctuation(c) || char.IsSymbol(c))
            {
                if (current.Length > 0) { yield return current.ToString(); current.Clear(); }
                yield return c.ToString();
                continue;
            }
            current.Append(c);
        }
        if (current.Length > 0)
            yield return current.ToString();
    }

    private IEnumerable<int> WordPiece(string word)
    {
        if (word.Length > 100)
        {
            yield return _unk;
            yield break;
        }
        List<int> pieces = [];
        int start = 0;
        while (start < word.Length)
        {
            int end = word.Length;
            int found = -1;
            while (start < end)
            {
                string piece = (start > 0 ? "##" : "") + word[start..end];
                if (_vocab.TryGetValue(piece, out int id))
                {
                    found = id;
                    break;
                }
                end--;
            }
            if (found < 0)
            {
                pieces.Clear();
                pieces.Add(_unk);
                break;
            }
            pieces.Add(found);
            start = end;
        }
        foreach (int id in pieces)
            yield return id;
    }

    private static string StripAccents(string text)
    {
        string decomposed = text.Normalize(NormalizationForm.FormD);
        StringBuilder builder = new(decomposed.Length);
        foreach (char c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                builder.Append(c);
        }
        return builder.ToString().Normalize(NormalizationForm.FormC);
    }

    private static bool IsCjk(char c) =>
        c is >= '一' and <= '鿿' or >= '㐀' and <= '䶿' or >= '豈' and <= '﫿';
}
