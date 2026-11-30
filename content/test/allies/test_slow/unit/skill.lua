function cast(me)
  local t = me:first("most_advanced")
  if t then
    me:slow(me:area("circle", { at = t, radius = P.radius }), { pct = P.pct, sec = P.sec })
  end
end
