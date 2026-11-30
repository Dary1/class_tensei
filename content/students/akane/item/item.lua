-- 攻撃を受けるたびに少し回復する
function on_hurt(me, attacker, amount)
  me:heal(me, { pct = P.heal_pct })
end
