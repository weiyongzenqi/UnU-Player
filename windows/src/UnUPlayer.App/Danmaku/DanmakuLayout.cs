namespace UnUPlayer.App.Danmaku;

/// <summary>
/// 滚动弹幕轨道分配器：同一轨道新弹幕不得追上前一条，条件为
/// (timeB - timeA) * speed >= widthA（前一条已完全进入屏幕）。
/// 轨道号 0 在最上方。
/// </summary>
public sealed class ScrollLaneAllocator
{
    private readonly double[] _enterTime;
    private readonly float[] _lastWidth;

    public ScrollLaneAllocator(int laneCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(laneCount);
        _enterTime = new double[laneCount];
        _lastWidth = new float[laneCount];
        Reset();
    }

    public int LaneCount => _enterTime.Length;

    /// <summary>查询可用轨道但不占用状态，供需要先准备可能失败载荷的调用方事务化预留。</summary>
    public int FindAvailableLane(double timeSec, float speed)
    {
        if (speed <= 0 || !float.IsFinite(speed)) return -1;
        for (var lane = 0; lane < _enterTime.Length; lane++)
        {
            var previous = _enterTime[lane];
            if (double.IsNegativeInfinity(previous) || (timeSec - previous) * speed >= _lastWidth[lane])
            {
                return lane;
            }
        }
        return -1;
    }

    /// <summary>提交由 FindAvailableLane 返回的轨道，调用方保证查询与提交之间没有其他分配。</summary>
    public void Occupy(int lane, double timeSec, float width)
    {
        if (lane < 0 || lane >= _enterTime.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(lane), "滚动弹幕轨道越界");
        }
        if (width < 0 || !float.IsFinite(width))
        {
            throw new ArgumentOutOfRangeException(nameof(width), "弹幕宽度无效");
        }
        _enterTime[lane] = timeSec;
        _lastWidth[lane] = width;
    }

    public void Reset()
    {
        Array.Fill(_enterTime, double.NegativeInfinity);
        Array.Clear(_lastWidth);
    }
}

/// <summary>
/// 顶部/底部固定弹幕轨道分配器：同轨道弹幕显示 durationSec 秒，期间占用；
/// 新弹幕寻找 occupiedUntil &lt;= timeSec 的轨道。轨道号 0 为最上方一条。
/// </summary>
public sealed class FixedLaneAllocator
{
    private readonly double[] _occupiedUntil;

    public FixedLaneAllocator(int laneCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(laneCount);
        _occupiedUntil = new double[laneCount];
        Reset();
    }

    public int LaneCount => _occupiedUntil.Length;

    public int FindAvailableLane(double timeSec)
    {
        for (var lane = 0; lane < _occupiedUntil.Length; lane++)
        {
            if (_occupiedUntil[lane] <= timeSec)
            {
                return lane;
            }
        }
        return -1;
    }

    public void Occupy(int lane, double timeSec, double durationSec)
    {
        if (lane < 0 || lane >= _occupiedUntil.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(lane), "固定弹幕轨道越界");
        }
        if (durationSec < 0 || double.IsNaN(durationSec))
        {
            throw new ArgumentOutOfRangeException(nameof(durationSec), "弹幕显示时长无效");
        }
        _occupiedUntil[lane] = timeSec + durationSec;
    }

    public void Reset() => Array.Fill(_occupiedUntil, double.NegativeInfinity);
}
