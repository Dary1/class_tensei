-- 前にいる敵を扇形におしもどす
function cast(me)
  local foes = me:area("cone", { dir = "facing", radius = P.radius, angle = P.angle })
  me:knockback(foes, { cells = P.cells })
end
