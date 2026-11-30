function cast(me)
  local t = me:first("weakest")
  if t then me:damage(t, { power = P.power }) end
end
