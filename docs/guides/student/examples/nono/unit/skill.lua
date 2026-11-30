-- いやしの雨: まわりの味方（自分も）を少しずつ回復する
function cast(me)
  local friends = me:area("self_circle", { radius = P.radius, side = "ally" })
  me:hot(friends, { pct = P.pct, sec = P.sec })
  me:log("いやしの雨！")
end
