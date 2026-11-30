-- 味方全員の攻撃を少し速くする
function cast(me)
  local friends = me:find("all", { side = "ally", count = P.count })
  me:buff(friends, { stat = "speed", pct = P.pct, sec = P.sec })
end
