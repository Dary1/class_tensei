-- 先頭の敵のまわりをまとめて遅くする（敵をダマにする）
function cast(me)
  local lead = me:first("most_advanced")
  if lead == nil then return end
  local foes = me:area("circle", { at = lead, radius = P.radius })
  me:slow(foes, { pct = P.slow_pct, sec = P.slow_sec })
  me:log("止まれ〜！")
end
