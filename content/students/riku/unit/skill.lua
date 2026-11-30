function cast(me)
  local foes = me:area("cone", { dir = "facing", radius = P.radius, angle = P.angle })
  me:damage(foes, { power = P.power })
end
