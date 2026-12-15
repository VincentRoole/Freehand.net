using System.Text;

namespace Freehand.Voice.Asr;

/// <summary>Словарь токенов GigaAM RNN-T (SentencePiece с маркером пробела <c>▁</c>).</summary>
public sealed class Vocabulary
{
    private const string BlankToken = "<blk>";
    private const string UnkToken = "<unk>";
    private const string SpaceMarker = "▁";

    private readonly string[] tokens;

    private Vocabulary(string[] tokens)
    {
        this.tokens = tokens;
        this.BlankIndex = Array.IndexOf(tokens, BlankToken);
        if (this.BlankIndex < 0)
        {
            throw new InvalidDataException($"Словарь модели должен содержать токен '{BlankToken}'.");
        }
    }

    public int Count => this.tokens.Length;

    public int BlankIndex { get; }

    public string this[int index] => this.tokens[index];

    public static Vocabulary Load(string path)
    {
        var lines = File.ReadAllLines(path);
        var parsed = new string[lines.Length];
        for (var i = 0; i < lines.Length; i++)
        {
            var space = lines[i].LastIndexOf(' ');
            parsed[i] = space < 0 ? lines[i] : lines[i][..space];
        }

        return new Vocabulary(parsed);
    }

    public string Decode(IReadOnlyList<int> ids)
    {
        var sb = new StringBuilder(ids.Count);
        foreach (var id in ids)
        {
            if (id == this.BlankIndex || id < 0 || id >= this.tokens.Length)
            {
                continue;
            }

            var token = this.tokens[id];
            if (token == UnkToken)
            {
                continue;
            }

            sb.Append(token.Replace(SpaceMarker, " "));
        }

        return sb.ToString();
    }
}
