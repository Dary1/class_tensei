-- ボスにだけ、ものすごい一撃
function cast(me)
  local boss = me:first("boss")
  if boss == nil then return end
  me:damage(boss, { power = P.power })
  me:log("いまだ！")
end
