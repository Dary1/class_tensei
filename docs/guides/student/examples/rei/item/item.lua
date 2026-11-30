-- 敵をたおすと、少しのあいだ攻撃が上がる
function on_kill(me, enemy)
  me:buff(me, { stat = "atk", pct = P.pct, sec = P.sec })
end
