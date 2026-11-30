-- 盤にいる味方全員の、残りのクールダウンを少し短くする
function cast(me)
  local friends = me:area("all", { side = "ally" })
  me:cooldown_cut(friends, { pct = P.pct })
end
