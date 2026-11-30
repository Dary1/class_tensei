function test_pushback()
  local W = test.world{ map = "test_line" }
  local me = W:me{ x = 4, y = 5, facing = 270 }
  W:enemy{ type = "grunt", lane = "A", level = 1 }
  W:run(3)
  W:cast(me)
  expect.no_error(W)
end
