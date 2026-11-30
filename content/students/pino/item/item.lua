function on_down(me)
  me:log("ちょっと寝るね…")
  me:after(P.delay, function()
    me:log("…まだ寝てる")
  end)
end
