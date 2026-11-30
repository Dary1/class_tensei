function on_timer(me)
  me:buff(me, { stat = "speed", pct = P.pct, sec = P.sec })
end
