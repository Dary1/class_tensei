-- ボスがいればボス、いなければいちばん強い敵の弱点を見つける
function cast(me)
  local t = me:first("boss") or me:first("strongest")
  if t == nil then return end
  me:mark(t, { pct = P.pct, sec = P.sec })
end
