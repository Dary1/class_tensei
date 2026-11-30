-- ときどき目の前の敵をしびれさせる
function on_timer(me)
  local e = me:first("nearest")
  if e then
    me:stun(e, { sec = P.sec })
  end
end
