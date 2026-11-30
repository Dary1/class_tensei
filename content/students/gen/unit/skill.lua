-- 自分のまわりをぐるっと斬る（道の曲がり角が得意）
function cast(me)
  local foes = me:area("self_circle", { radius = P.radius })
  me:damage(foes, { power = P.power })
  me:log("ぐるぐる〜")
end
