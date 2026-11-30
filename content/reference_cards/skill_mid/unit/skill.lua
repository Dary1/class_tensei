function cast(me)
  local t = me:first("most_advanced")
  if t == nil then return end
  local foes = me:area("circle", { at = t, radius = P.radius })
  me:damage(foes, { power = P.power })
  me:slow(foes, { pct = P.pct, sec = P.sec })
end
