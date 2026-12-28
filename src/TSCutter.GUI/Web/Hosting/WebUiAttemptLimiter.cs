using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace TSCutter.GUI.Web;

/// <summary>
/// 按来源地址限制认证尝试：每个地址每分钟最多 8 次，同时记录的地址最多 1024 个，超过后拒绝新地址。
/// 登录口令的每次尝试都计入；MCP 访问令牌只计入失败的尝试，并在核对令牌之前用 <see cref="IsBlocked"/> 拒绝已达上限的地址，
/// 达到上限后即使猜中也不能通过。
/// </summary>
internal sealed class WebUiAttemptLimiter
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, (DateTimeOffset Since, int Count)> attempts = [];

    /// <summary>该地址的尝试次数已达上限时返回 true，不计入新的尝试。</summary>
    internal bool IsBlocked(string address)
    {
        lock (gate)
        {
            Prune(DateTimeOffset.UtcNow);
            return attempts.TryGetValue(address, out var previous) && previous.Count >= 8;
        }
    }

    /// <summary>记一次尝试；该地址的尝试次数已达上限时返回 false。</summary>
    internal bool Allow(string address)
    {
        lock (gate)
        {
            var now = DateTimeOffset.UtcNow;
            Prune(now);
            if (!attempts.TryGetValue(address, out var previous))
            {
                if (attempts.Count >= 1024)
                    return false;
                attempts[address] = (now, 1);
                return true;
            }
            if (previous.Count >= 8)
                return false;
            attempts[address] = (previous.Since, previous.Count + 1);
            return true;
        }
    }

    private void Prune(DateTimeOffset now)
    {
        foreach (var key in attempts.Where(pair => now - pair.Value.Since >= TimeSpan.FromMinutes(1)).Select(pair => pair.Key).ToArray())
            attempts.Remove(key);
    }
}
