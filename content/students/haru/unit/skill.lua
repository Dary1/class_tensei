function cast(me)
  local friends = me:find("lowest_hp_pct", { side = "ally", count = P.count })
  me:shield(friends, { pct = P.shield_pct, sec = P.sec })
end
