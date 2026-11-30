using Dapper;
using Tensei.Server.Data;
using Tensei.Server.Infra;

namespace Tensei.Server.Services;

/// <summary>Equipment lock (40-server §7): from scan start until publication, and during a preview scan.</summary>
public sealed class LockState(Db db, IClock clock)
{
    static readonly string[] Locking = ["scanning", "scan_failed", "simulating", "playing", "needs_teacher"];
    volatile bool _preview;
    public bool PreviewActive { get => _preview; set => _preview = value; }

    public bool IsLocked()
    {
        if (_preview) return true;
        var st = db.Q(c => c.ExecuteScalar<string?>("SELECT status FROM days WHERE date=@d", new { d = Jst.DateStr(Jst.Date(clock.Now)) }));
        return st != null && Locking.Contains(st);
    }
}

public sealed class ShopException(string message) : Exception(message);

public sealed class ShopService(Db db, Catalog catalog, LockState locks, IClock clock, RulesProvider rules)
{
    public const string LockedMessage = "ウェーブ中は変更できません";

    public long Balance(string sid) => db.Q(c => c.ExecuteScalar<long>("SELECT COALESCE(SUM(delta),0) FROM gold_ledger WHERE student_id=@sid", new { sid }));

    public List<(string ItemId, long PricePaid, string BoughtAt)> Inventory(string sid) => db.Q(c => c.Query<(string, long, string)>(
        "SELECT item_id, price_paid, bought_at FROM inventory WHERE student_id=@sid ORDER BY bought_at", new { sid }).ToList());

    /// <summary>slot (1..3) → item id</summary>
    public Dictionary<int, string> Equipment(string sid) => db.Q(c => c.Query<(long Slot, string ItemId)>(
        "SELECT slot, item_id FROM equipment WHERE student_id=@sid", new { sid }).ToDictionary(x => (int)x.Slot, x => x.ItemId));

    public List<LedgerRow> Ledger(string sid) => db.Q(c => c.Query<LedgerRow>(
        "SELECT * FROM gold_ledger WHERE student_id=@sid ORDER BY id DESC", new { sid }).ToList());

    /// <summary>POST /shop/buy/{itemId}: approved + priced, not owned, enough gold, not locked → one transaction.</summary>
    public void Buy(string sid, string itemId)
    {
        if (locks.IsLocked()) throw new ShopException(LockedMessage);
        var item = catalog.FindShopItem(itemId) ?? throw new ShopException("このアイテムは買えません");
        if (item.Price is not { } price) throw new ShopException("値段がまだ決まっていません");
        db.Tx((c, tx) =>
        {
            if (c.ExecuteScalar<long>("SELECT COUNT(*) FROM inventory WHERE student_id=@sid AND item_id=@itemId", new { sid, itemId }, tx) > 0)
                throw new ShopException("もう持っています");
            var bal = c.ExecuteScalar<long>("SELECT COALESCE(SUM(delta),0) FROM gold_ledger WHERE student_id=@sid", new { sid }, tx);
            if (bal < price) throw new ShopException("ゴールドが足りません");
            var now = Jst.Iso(clock.Now);
            c.Execute("INSERT INTO gold_ledger(student_id,delta,reason,ref,created_at) VALUES(@sid,@d,'purchase',@itemId,@now)",
                new { sid, d = -price, itemId, now }, tx);
            c.Execute("INSERT INTO inventory(student_id,item_id,price_paid,bought_at) VALUES(@sid,@itemId,@price,@now)",
                new { sid, itemId, price, now }, tx);
        });
    }

    /// <summary>POST /equip {slot, item_id|null}: owned, not in another slot, not locked.</summary>
    public void Equip(string sid, int slot, string? itemId)
    {
        var slots = rules.Economy().EquipSlots;
        if (slot < 1 || slot > Math.Min(3, slots)) throw new ShopException("スロットが正しくありません");
        if (locks.IsLocked()) throw new ShopException(LockedMessage);
        db.Tx((c, tx) =>
        {
            if (string.IsNullOrEmpty(itemId))
            {
                c.Execute("DELETE FROM equipment WHERE student_id=@sid AND slot=@slot", new { sid, slot }, tx);
                return;
            }
            if (c.ExecuteScalar<long>("SELECT COUNT(*) FROM inventory WHERE student_id=@sid AND item_id=@itemId", new { sid, itemId }, tx) == 0)
                throw new ShopException("持っていないアイテムです");
            var other = c.ExecuteScalar<long?>("SELECT slot FROM equipment WHERE student_id=@sid AND item_id=@itemId", new { sid, itemId }, tx);
            if (other != null && other != slot) throw new ShopException("ほかのスロットで装備中です");
            c.Execute("INSERT INTO equipment(student_id,slot,item_id) VALUES(@sid,@slot,@itemId) ON CONFLICT(student_id,slot) DO UPDATE SET item_id=excluded.item_id",
                new { sid, slot, itemId }, tx);
        });
    }
}
