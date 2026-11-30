function cast(me)
  local friends = me:area("self_circle", { radius = P.radius, side = "ally" })
  me:hot(friends, { power = P.power, sec = P.sec })
end
