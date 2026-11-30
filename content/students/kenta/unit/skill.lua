function cast(me)
  local friends = me:area("self_circle", { radius = P.radius, side = "ally" })
  me:buff(friends, { stat = "atk", pct = P.pct, sec = P.sec })
end
