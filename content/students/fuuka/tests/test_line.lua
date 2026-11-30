function test_line_hits_in_front()
  local W = test.world{ map = "test_line" }
  local me = W:me{ x = 3, y = 5, facing = 90, items = { "self" } }
  local front = W:enemy{ type = "dummy", x = 6, y = 5 }
  local side = W:enemy{ type = "dummy", x = 3, y = 8 }
  W:cast(me)
  expect.lt(front.hp, front.max_hp)
  expect.eq(side.hp, side.max_hp)
  W:fire(me, "on_wave_start")
  expect.has(me, "buff")
end
