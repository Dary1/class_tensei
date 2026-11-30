function cast(me)
  local targets = me:find("ranged", { count = P.count })
  me:damage(targets, { power = P.power })
end
