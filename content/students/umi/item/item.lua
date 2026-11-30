-- 最初に、いちばん後ろの敵に印をつけておく
function on_wave_start(me)
  me:after(P.sec, function()
    local t = me:first("least_advanced", { range = me.range })
    if t then
      me:mark(t, { pct = P.pct, sec = P.sec })
    end
  end)
end
