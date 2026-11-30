-- まず遅くして、少したってから同じ場所にダメージ
function cast(me)
  local lead = me:first("most_advanced")
  if lead == nil then return end
  local spot = { x = lead.x, y = lead.y }
  me:slow(me:area("circle", { at = spot, radius = P.radius }), { pct = P.slow_pct, sec = P.slow_sec })
  me:after(P.delay, function()
    me:damage(me:area("circle", { at = spot, radius = P.radius }), { power = P.power })
  end)
end
