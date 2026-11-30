function on_kill(me, enemy)
  me:cooldown_cut(me, { pct = P.pct })
end
