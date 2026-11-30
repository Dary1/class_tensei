-- 倒した敵のまわりにも少しダメージ
function on_kill(me, enemy)
  local near = me:area("circle", { at = enemy, radius = P.radius })
  me:damage(near, { power = P.power })
end
