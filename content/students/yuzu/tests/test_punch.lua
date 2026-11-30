function test_punch_strongest()
  local W = test.world{ map = "test_open" }
  local me = W:me{ x = 5, y = 5 }
  local big = W:enemy{ type = "dummy_boss", x = 6, y = 5 }
  local small = W:enemy{ type = "dummy", x = 6, y = 6 }
  W:cast(me)
  expect.lt(big.hp, big.max_hp)
  expect.eq(small.hp, small.max_hp)
end
