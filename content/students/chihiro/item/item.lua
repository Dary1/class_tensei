function on_attack(me, target)
  me:slow(target, { pct = P.pct, sec = P.sec })
end
