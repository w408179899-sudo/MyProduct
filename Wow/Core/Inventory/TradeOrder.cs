using System.Security.Cryptography;

namespace Wow.Core.Inventory;

internal static class TradeOrder
{
    internal static void Shuffle(Span<BagItem> items)
    {
        if (items.Length < 2) return;
        do
        {
            for (var i = items.Length - 1; i > 0; i--)
            {
                var j = RandomNumberGenerator.GetInt32(i + 1);
                (items[i], items[j]) = (items[j], items[i]);
            }
        }
        while (items.Length >= 3 && (Ordered(items, 1) || Ordered(items, -1)));

        static bool Ordered(ReadOnlySpan<BagItem> items, int direction)
        {
            for (var i = 1; i < items.Length; i++)
                if ((items[i].Bag, items[i].Slot).CompareTo((items[i - 1].Bag, items[i - 1].Slot)) * direction <= 0)
                    return false;
            return true;
        }
    }
}
