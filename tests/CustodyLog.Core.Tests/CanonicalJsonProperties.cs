using System.Globalization;
using System.Text;
using CsCheck;
using CustodyLog.Core.Ledger;
using CustodyLog.Core.Tests.Support;

namespace CustodyLog.Core.Tests;

/// <summary>Canonical payload JSON: one spelling per payload. Pure code: 10,000 runs per seed, 3 seeds.</summary>
public sealed class CanonicalJsonProperties
{
    [Fact]
    public void ParseOfWriteIsTheSamePayload() => Prop.ForAll(Gens.AnyPayload, payload =>
        {
            var text = CanonicalPayloadJson.Write(payload);
            Assert.True(CanonicalPayloadJson.TryParseCanonical(text, out var parsed), text);
            Assert.Equal(payload, parsed);
            Assert.DoesNotContain('\n', text);
        });

    [Fact]
    public void WriteIsTheOnlyAcceptedSpelling() =>
        Prop.ForAll(Gen.Select(Gens.AnyPayload, Gen.Int), t =>
        {
            var (payload, choiceSeed) = t;
            var canonical = CanonicalPayloadJson.Write(payload);
            var respelled = Respell(payload, new Random(choiceSeed));
            if (respelled == canonical)
            {
                respelled = " " + canonical;
            }

            // Same meaning: a strict JSON parser reads the same payload ...
            Assert.True(CanonicalPayloadJson.TryParse(respelled, out var meaning), respelled);
            Assert.Equal(payload, meaning);

            // ... but only the canonical spelling is accepted as stored text.
            Assert.False(CanonicalPayloadJson.TryParseCanonical(respelled, out _), respelled);
        });

    [Theory]
    [InlineData("{}", true)]
    [InlineData("{\"a\":\"\"}", true)]
    [InlineData("{\"a\":\"\\u001f\"}", true)]
    [InlineData("{\"a\":\"\\u001F\"}", false)]
    [InlineData("{\"a\":\"\\n\"}", false)]
    [InlineData("{\"a\":\"\u2028/\u007f\"}", true)]
    [InlineData("{\"a\":\"\\/\"}", false)]
    [InlineData("{\"b\":\"\",\"a\":\"\"}", false)]
    [InlineData("{\"a\":\"\",\"a\":\"\"}", false)]
    [InlineData("{\"a\":1}", false)]
    [InlineData("{\"a\":null}", false)]
    [InlineData("[]", false)]
    [InlineData("", false)]
    [InlineData("{", false)]
    [InlineData("{\"a\":\"x\"}x", false)]
    [InlineData("{\"a\":\"x\",}", false)]
    [InlineData("{\"a\" :\"x\"}", false)]
    [InlineData("{\"a\":\"\\ud800\"}", false)]
    [InlineData("{\"a\":\"\\u00e9\"}", false)]
    [InlineData("{\"a\":\"\u0001\"}", false)]
    [InlineData("{\"\uffff\":\"\",\"\U0001F512\":\"\"}", true)]
    [InlineData("{\"\U0001F512\":\"\",\"\uffff\":\"\"}", false)]
    public void CanonicalExamples(string text, bool canonical) =>
        Assert.Equal(canonical, CanonicalPayloadJson.TryParseCanonical(text, out _));

    [Fact]
    public void LoneSurrogatesCannotBeWritten()
    {
        Assert.False(CanonicalPayloadJson.TryWrite(Payload.Of(("a", "\ud800")), out _));
        Assert.False(CanonicalPayloadJson.TryWrite(Payload.Of(("\udc00", "")), out _));
        Assert.Throws<ArgumentException>(() =>
            CanonicalPayloadJson.Write(Payload.Of(("a", "x\udbff")))
        );
    }

    /// <summary>
    /// Writes the same payload in some other valid JSON spelling: whitespace between tokens, a different member
    /// order, and optional escapes (<c>\uXXXX</c> with either hex case, short escapes, <c>\/</c>).
    /// </summary>
    private static string Respell(Payload payload, Random random)
    {
        string Ws() => random.Next(6) == 0 ? new[] { " ", "\n", "\t", "\r\n" }[random.Next(4)] : "";

        var pairs = payload.Pairs.ToList();
        if (pairs.Count > 1 && random.Next(3) == 0)
        {
            var i = random.Next(pairs.Count);
            var j = random.Next(pairs.Count);
            (pairs[i], pairs[j]) = (pairs[j], pairs[i]);
        }

        var json = new StringBuilder();
        json.Append(Ws()).Append('{');
        for (var i = 0; i < pairs.Count; i++)
        {
            json.Append(i == 0 ? "" : ",").Append(Ws());
            AppendString(json, pairs[i].Key, random);
            json.Append(Ws()).Append(':').Append(Ws());
            AppendString(json, pairs[i].Value, random);
            json.Append(Ws());
        }

        return json.Append('}').Append(Ws()).ToString();
    }

    private static void AppendString(StringBuilder json, string value, Random random)
    {
        json.Append('"');
        foreach (var c in value)
        {
            var escape = random.Next(8) == 0;
            switch (c)
            {
                case '\n' when escape:
                    json.Append("\\n");
                    break;
                case '\t' when escape:
                    json.Append("\\t");
                    break;
                case '\r' when escape:
                    json.Append("\\r");
                    break;
                case '\b' when escape:
                    json.Append("\\b");
                    break;
                case '\f' when escape:
                    json.Append("\\f");
                    break;
                case '/' when escape:
                    json.Append("\\/");
                    break;
                case var _ when escape:
                    var hex = ((int)c).ToString("x4", CultureInfo.InvariantCulture);
                    json.Append("\\u").Append(random.Next(2) == 0 ? hex : hex.ToUpperInvariant());
                    break;
                case '"':
                    json.Append("\\\"");
                    break;
                case '\\':
                    json.Append("\\\\");
                    break;
                case < ' ':
                    json.Append("\\u")
                        .Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    break;
                default:
                    json.Append(c);
                    break;
            }
        }

        json.Append('"');
    }
}
