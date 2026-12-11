using SwiftlyS2.Shared.Players;

namespace zHitDamage7MC.Shared;

public interface IZHitDamageApi
{
    void GiveClientAccess(IPlayer player);

    void TakeClientAccess(IPlayer player);

    bool HasClientAccess(IPlayer player);

    bool IsClientEnabled(IPlayer player);

    void SetClientEnabled(IPlayer player, bool enabled);
}

