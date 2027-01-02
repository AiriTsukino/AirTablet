using System.Numerics;

namespace VenueStudio;

// Arm only after a matching summon. A disappearance near the player is
// normally a manual dismissal. Never loop commands on a failed summon.
internal sealed class MinionWatch
{
    private Vector3? lastPosition;
    private long? missingSince;
    private long cooldown;

    internal void Reset()
    {
        lastPosition = null;
        missingSince = null;
    }

    internal bool ShouldSummon(long now, Vector3 player, Vector3? host, bool ready)
    {
        if (host is { } position)
        {
            lastPosition = position;
            missingSince = null;
            return false;
        }
        if (lastPosition is not { } last) return false;
        if (missingSince == null && Vector3.DistanceSquared(player,last) < 25)
        {
            Reset();
            return false;
        }
        missingSince ??= now;
        if (now - missingSince > 30000) { Reset(); return false; }
        if (!ready || now - missingSince < 2500 || now < cooldown) return false;
        Reset();
        cooldown = now + 15000;
        return true;
    }
}
