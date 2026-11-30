function test_cast()
  local W = test.world{ map = "test_open" }
  local me = W:me{ x = 5, y = 5 }
  W:cast(me)
  expect.no_error(W)
end
