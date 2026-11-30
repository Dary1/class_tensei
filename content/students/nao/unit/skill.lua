-- 遠くから撃ってくる敵を弱くする（タンクを守る）
function cast(me)
  local archers = me:find("ranged", { count = P.count })
  if #archers == 0 then
    archers = me:find("most_advanced", { count = P.count })
  end
  me:weaken(archers, { pct = P.pct, sec = P.sec })
end
