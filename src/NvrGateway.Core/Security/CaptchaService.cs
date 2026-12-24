using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using NvrGateway.Contracts;

namespace NvrGateway.Core.Security;

/// <summary>
/// 服务端生成并一次性校验的图形验证码，仅保存在当前进程内存中。
/// 验证码答案不下发到响应，图片以随机顺序字符加干扰元素渲染为 SVG。
/// </summary>
public sealed class CaptchaService
{
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    private const int CodeLength = 4;
    private const int MaxActiveCaptcha = 500;
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan CleanupInterval = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<string, CaptchaEntry> _captchas = new(StringComparer.Ordinal);
    private long _lastCleanupTicks;

    public (string ChallengeId, string Svg) Issue()
    {
        var code = new string(Enumerable.Range(0, CodeLength)
            .Select(_ => Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)])
            .ToArray());

        var challengeId = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24))
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');

        CleanupExpired();
        _captchas[challengeId] = new CaptchaEntry(code, DateTimeOffset.UtcNow.Add(Lifetime));
        return (challengeId, RenderSvg(code));
    }

    public CaptchaResult Validate(string? challengeId, string? input)
    {
        if (string.IsNullOrWhiteSpace(challengeId) || string.IsNullOrWhiteSpace(input))
        {
            return CaptchaResult.Missing;
        }

        // 无论成功或失败都消费该验证码，防止同一挑战被重复尝试。
        if (!_captchas.TryRemove(challengeId, out var entry))
        {
            return CaptchaResult.Expired;
        }

        if (DateTimeOffset.UtcNow >= entry.ExpiresAt)
        {
            return CaptchaResult.Expired;
        }

        var normalized = input.Trim().ToUpperInvariant();
        return FixedTimeEquals(normalized, entry.Code)
            ? CaptchaResult.Valid
            : CaptchaResult.Invalid;
    }

    private void CleanupExpired()
    {
        var nowTicks = DateTimeOffset.UtcNow.Ticks;
        if (nowTicks - Interlocked.Read(ref _lastCleanupTicks) < CleanupInterval.Ticks &&
            _captchas.Count <= MaxActiveCaptcha)
        {
            return;
        }

        Interlocked.Exchange(ref _lastCleanupTicks, nowTicks);
        foreach (var pair in _captchas)
        {
            if (pair.Value.ExpiresAt.Ticks <= nowTicks)
            {
                _captchas.TryRemove(pair.Key, out _);
            }
        }

        if (_captchas.Count > MaxActiveCaptcha)
        {
            foreach (var oldest in _captchas.OrderBy(item => item.Value.ExpiresAt)
                         .Take(_captchas.Count - MaxActiveCaptcha))
            {
                _captchas.TryRemove(oldest.Key, out _);
            }
        }
    }

    private static string RenderSvg(string code)
    {
        // 6 个槽位随机分配真字符与干扰字符；真字符按 code 顺序占据从左到右的槽位，
        // 保证人眼按位置读出的顺序就是答案，同时打乱 SVG 元素输出顺序避免源码直接拼出答案。
        const int slotCount = 6;
        var slots = Enumerable.Range(0, slotCount).ToArray();
        for (var i = slots.Length - 1; i > 0; i--)
        {
            var j = RandomNumberGenerator.GetInt32(i + 1);
            (slots[i], slots[j]) = (slots[j], slots[i]);
        }

        var glyphs = new (int Slot, char Value, bool Decoy)[slotCount];
        var trueSlots = slots.Take(CodeLength).OrderBy(slot => slot).ToArray();
        for (var i = 0; i < CodeLength; i++)
        {
            glyphs[trueSlots[i]] = (trueSlots[i], code[i], false);
        }

        foreach (var slot in slots.Skip(CodeLength))
        {
            glyphs[slot] = (slot, Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)], true);
        }

        for (var i = glyphs.Length - 1; i > 0; i--)
        {
            var j = RandomNumberGenerator.GetInt32(i + 1);
            (glyphs[i], glyphs[j]) = (glyphs[j], glyphs[i]);
        }

        var parts = new List<string>
        {
            "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"132\" height=\"42\" viewBox=\"0 0 132 42\">",
            "<rect width=\"132\" height=\"42\" fill=\"#f1f4f8\"/>"
        };

        for (var i = 0; i < 6; i++)
        {
            var x1 = Next(0, 132);
            var y1 = Next(0, 42);
            var x2 = Next(0, 132);
            var y2 = Next(0, 42);
            parts.Add($"<line x1=\"{x1}\" y1=\"{y1}\" x2=\"{x2}\" y2=\"{y2}\" stroke=\"{DecoyColor()}\" stroke-width=\"{Next(1, 2)}\" opacity=\"0.7\"/>");
        }

        for (var i = 0; i < 28; i++)
        {
            parts.Add($"<circle cx=\"{Next(0, 132)}\" cy=\"{Next(0, 42)}\" r=\"{Next(1, 2)}\" fill=\"{DecoyColor()}\" opacity=\"0.65\"/>");
        }

        foreach (var glyph in glyphs)
        {
            var x = 10 + glyph.Slot * 20 + Next(-2, 3);
            var y = 29 + Next(-3, 3);
            var angle = Next(-18, 18);
            var size = glyph.Decoy ? Next(18, 22) : Next(22, 26);
            var color = glyph.Decoy ? "#a4aeb9" : GlyphColor();
            parts.Add($"<text x=\"{x}\" y=\"{y}\" font-family=\"Consolas,monospace\" font-size=\"{size}\" font-weight=\"700\" fill=\"{color}\" transform=\"rotate({angle} {x} {y})\">{glyph.Value}</text>");
        }

        parts.Add("</svg>");
        return string.Concat(parts);
    }

    private static int Next(int minInclusive, int maxExclusive)
        => RandomNumberGenerator.GetInt32(minInclusive, maxExclusive);

    private static string GlyphColor()
    {
        var palette = new[] { "#1f3a5f", "#2b4c3f", "#5a2e3a", "#243b53" };
        return palette[RandomNumberGenerator.GetInt32(palette.Length)];
    }

    private static string DecoyColor()
    {
        var palette = new[] { "#b9c4d0", "#c7d0da", "#aebbc7", "#d3dbe3" };
        return palette[RandomNumberGenerator.GetInt32(palette.Length)];
    }

    private static bool FixedTimeEquals(string left, string right)
    {
        var leftHash = SHA256.HashData(Encoding.UTF8.GetBytes(left));
        var rightHash = SHA256.HashData(Encoding.UTF8.GetBytes(right));
        return CryptographicOperations.FixedTimeEquals(leftHash, rightHash);
    }

    private sealed record CaptchaEntry(string Code, DateTimeOffset ExpiresAt);
}

public enum CaptchaResult
{
    Valid,
    Missing,
    Invalid,
    Expired
}
