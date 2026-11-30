function on_wave_start(me)
  me:buff(me, { stat = "speed", pct = P.pct, sec = P.sec })
end
