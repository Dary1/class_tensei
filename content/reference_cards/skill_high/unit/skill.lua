function cast(me)
  local foes = me:area("self_circle", { radius = P.radius })
  me:damage(foes, { power = P.power })
  me:stun(foes, { sec = P.sec })
end
