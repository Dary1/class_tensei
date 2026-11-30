-- なんとなく自分の射程をのばす
function cast(me)
  local t = me:now()
  me:buff(me:find("self", { side = "ally" }), { stat = "range", pct = P.pct, sec = P.sec })
  me:log("いま" .. t .. "秒")
end
