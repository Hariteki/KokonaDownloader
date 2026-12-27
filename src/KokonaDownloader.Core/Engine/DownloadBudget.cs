namespace KokonaDownloader.Core.Engine;

/// <summary>按正在下载的任务分配带宽。aria2 的并发参数最小为 1，抢到最后一个名额时由分段队列让位。</summary>
internal readonly record struct DownloadBudget(int SegmentSlots, long SegmentRate, int AriaSlots, long AriaRate)
{
    internal static DownloadBudget Split(int slots, long rate, int segments, int aria)
    {
        int available = Math.Max(0, slots - aria);
        int running = Math.Min(available, segments);
        int ariaSlots = Math.Max(1, slots - running);
        rate = Math.Max(0, rate);
        if (running == 0 || aria == 0 || rate == 0)
            return new(available, rate, ariaSlots, rate);

        // 限速 0 表示无限制，极低的正数不能因取整而变成 0。
        long share = Math.Max(1, rate / (running + aria));
        return new(available, share * running, ariaSlots, Math.Max(1, rate - share * running));
    }
}
