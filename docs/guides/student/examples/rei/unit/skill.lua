-- ねらい撃ち: いちばん進んでいる敵に、強い一撃
function cast(me)
  local target = me:first("most_advanced")
  if target == nil then
    return
  end
  me:damage(target, { power = P.power })
  me:log("ねらい撃ち！")
end
