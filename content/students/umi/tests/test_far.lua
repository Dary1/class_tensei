function test_hits_farthest()
  local W = test.world{ map = "test_open" }
  local me = W:me{ x = 3, y = 5, items = { "self" } }
  local near = W:enemy{ type = "dummy", x = 4, y = 5 }
  local far = W:enemy{ type = "dummy", x = 7, y = 5 }
  W:cast(me)
  expect.lt(far.hp, far.max_hp)
  expect.eq(near.hp, near.max_hp)
  W:fire(me, "on_wave_start")
  W:run(11)
  expect.no_error(W)
end
