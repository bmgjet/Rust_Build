using UnityEngine;

// WaterBody data subset (AddToWaterMap reads Type / GetTopologyMask). Rendering/registration removed.

public enum WaterBodyType
{
    Ocean = 1,
    River = 2,
    Lake = 4,
    Pool = 8,
    Moonpool = 0x10,
    Radioactive = 0x20
}

public class WaterBody : MonoBehaviour
{
    public enum FishingTag
    {
        MoonPool = 1,
        River = 2,
        Ocean = 4,
        Swamp = 8,
        DeepSea = 0x10
    }

    public WaterBodyType Type = WaterBodyType.Lake;
    public Collider[] Triggers;
    public bool IsOcean;
    public FishingTag FishingType;

    public float MinWaterLevel()
    {
        float num = transform.position.y;
        if (Triggers == null || Triggers.Length == 0) return num;
        foreach (Collider collider in Triggers)
            if (!(collider == null)) num = Mathf.Min(num, collider.bounds.max.y);
        return num;
    }

    public int GetTopologyMask()
    {
        return Type switch
        {
            WaterBodyType.Lake => 65536,
            WaterBodyType.Ocean => 128,
            WaterBodyType.River => 16384,
            WaterBodyType.Moonpool => 128,
            WaterBodyType.Pool => 65536,
            _ => 65536,
        };
    }
}
