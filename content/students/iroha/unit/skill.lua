-- 体力の多い敵ほど、毒がよくきく
function cast(me)
  local big = me:find("strongest", { count = P.count })
  me:dot(big, { power = P.power, sec = P.sec })
end
