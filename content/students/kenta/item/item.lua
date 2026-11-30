function on_wave_start(me)
  local friends = me:area("self_circle", { radius = P.radius, side = "ally" })
  me:buff(friends, { stat = "range", pct = P.pct, sec = P.sec })
end
