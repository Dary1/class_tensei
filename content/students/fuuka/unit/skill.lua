-- 向いている方向にまっすぐ撃ちぬく
function cast(me)
  local foes = me:area("line", { dir = "facing", length = P.length, width = P.width })
  me:damage(foes, { power = P.power })
end
