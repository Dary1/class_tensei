-- 射程のいちばん遠くにいる敵をねらう
function cast(me)
  local t = me:first("farthest")
  if t == nil then return end
  me:damage(t, { power = P.power })
end
