function cast(me)
  local e = me:first("nearest")
  if e == nil then return end
  me:damage(e, { power = P.power })
  me:stun(e, { sec = P.sec })
end
