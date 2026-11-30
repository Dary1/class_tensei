function cast(me)
  local t = me:first("strongest")
  if t == nil then return end
  me:damage(t, { power = P.power })
  me:log("ドーン！")
end
