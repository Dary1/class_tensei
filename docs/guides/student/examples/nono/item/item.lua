-- 決まった時間ごとに、自分にシールドをはる
function on_timer(me)
  me:shield(me, { pct = P.pct, sec = P.sec })
end
