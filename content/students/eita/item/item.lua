function on_skill(me)
  local boss = me:first("boss")
  if boss then
    me:mark(boss, { pct = P.mark_pct, sec = P.mark_sec })
  end
end
