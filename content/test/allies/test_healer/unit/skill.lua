function cast(me)
  me:heal(me:find("lowest_hp_pct", { side = "ally" }), { pct = P.pct })
end
