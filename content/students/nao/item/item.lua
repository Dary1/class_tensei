function on_hurt(me, attacker, amount)
  if attacker then
    me:weaken(attacker, { pct = P.pct, sec = P.sec })
  end
end
