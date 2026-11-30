function cast(me)
  local friends = me:find("lowest_hp_pct", { side = "ally", count = P.count })
  me:heal(friends, { pct = P.heal_pct })
end
