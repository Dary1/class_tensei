-- スキル: まわりの味方に継続回復がかかる
function test_skill_heals_nearby_ally()
  local W = test.world{ map = "test_open" }
  local me = W:me{ x = 5, y = 5 }
  local friend = W:ally{ template = "test_tank", x = 6, y = 5 }
  W:cast(me)
  W:run(0.5)
  expect.has(friend, "hot")
  expect.has(me, "hot")
  expect.no_error(W)
end

-- スキル: 遠くの味方にはかからない
function test_skill_does_not_reach_far_ally()
  local W = test.world{ map = "test_open" }
  local me = W:me{ x = 2, y = 2 }
  local far = W:ally{ template = "test_tank", x = 12, y = 12 }
  W:cast(me)
  W:run(0.5)
  expect.truthy(not far:has("hot"), "遠くの味方まで回復している")
  expect.no_error(W)
end

-- アイテム: タイマーでシールドがはられる
function test_item_shield_on_timer()
  local W = test.world{ map = "test_open" }
  local me = W:me{ x = 5, y = 5, items = { "self" } }
  W:fire(me, "on_timer")
  expect.has(me, "shield")
  expect.no_error(W)
end
