-- こっちを見ろ！: まわりの敵を引きつけて、自分にシールドをはる
function cast(me)
  local foes = me:area("self_circle", { radius = P.radius })
  me:taunt(foes, { sec = P.taunt_sec })
  me:shield(me, { pct = P.shield_pct, sec = P.shield_sec })
  me:log("こっちだ！")
end
