-- 倒れた味方を早く起こす。いなければ、しびれている味方を治す
function cast(me)
  local down = me:find("down", { side = "ally", count = P.count })
  if #down > 0 then
    me:hasten_revive(down, { sec = P.sec })
  else
    me:cleanse(me:find("lowest_hp_pct", { side = "ally", count = P.count }))
  end
end
