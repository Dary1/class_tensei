-- 倒れたとき、まわりの味方を少しずつ回復
function on_down(me)
  local friends = me:area("self_circle", { radius = P.radius, side = "ally" })
  me:hot(friends, { power = P.power, sec = P.sec })
end
