function on_skill(me)
  local friends = me:find("lowest_hp_pct", { side = "ally" })
  me:cooldown_cut(friends, { pct = P.pct })
end
