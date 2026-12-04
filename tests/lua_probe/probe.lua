-- Lua number/text probe helpers (REQ-0031). Loaded once per sandbox by Tensei.Library's LuaProbe before the cases.
-- Nothing here turns a number into text or text into a number with the conversions under test: numbers are built
-- from integer digits and exact halvings/doublings, and printed by exact digit extraction.
P = {}

-- non-negative integer < 2^53 (or negative) → decimal text, without tostring / ..-coercion of the number
function P.int(x)
  if x == 0 then return "0" end
  local neg = x < 0
  if neg then x = -x end
  local t = {}
  while x > 0 do
    local d = x % 10
    t[#t + 1] = string.char(48 + d)
    x = (x - d) / 10
  end
  local r = {}
  for i = #t, 1, -1 do r[#r + 1] = t[i] end
  return (neg and "-" or "") .. table.concat(r)
end

-- "m,e" → m * 2^e exactly (m: decimal integer |m| < 2^53); also inf, -inf, nan, -0
function P.num(s)
  if s == "inf" then return 1 / 0 end
  if s == "-inf" then return -1 / 0 end
  if s == "nan" then return 0 / 0 end
  if s == "-0" then local z = 0; return -z end
  local i, n = 1, #s
  local neg = false
  if string.byte(s, 1) == 45 then neg = true; i = 2 end
  local m = 0
  while i <= n do
    local b = string.byte(s, i)
    if b == 44 then break end
    m = m * 10 + (b - 48)
    i = i + 1
  end
  i = i + 1
  local eneg = false
  if string.byte(s, i) == 45 then eneg = true; i = i + 1 end
  local e = 0
  while i <= n do
    e = e * 10 + (string.byte(s, i) - 48)
    i = i + 1
  end
  if eneg then
    for _ = 1, e do m = m / 2 end
  else
    for _ = 1, e do m = m * 2 end
  end
  if neg then m = -m end
  return m
end

-- exact value as "m,e" with m odd (or nan/inf/-inf/0/-0); nil → "nil", booleans → "true"/"false"
function P.bits(x)
  if x == nil then return "nil" end
  if x == true then return "true" end
  if x == false then return "false" end
  if x ~= x then return "nan" end
  if x == 1 / 0 then return "inf" end
  if x == -1 / 0 then return "-inf" end
  if x == 0 then
    if 1 / x < 0 then return "-0" end
    return "0"
  end
  local s = ""
  if x < 0 then s = "-"; x = -x end
  local e = 0
  while x ~= math.floor(x) do x = x * 2; e = e - 1 end
  while x >= 9007199254740992 do x = x / 2; e = e + 1 end
  while x % 2 == 0 do x = x / 2; e = e + 1 end
  return s .. P.int(x) .. "," .. P.int(e)
end

-- characters of one class over every UTF-16 code unit 1..65535, in blocks of 256: "<count>:<hash of block counts>"
function P.class(c)
  local pat = "%" .. c
  local cnt, h = 0, 0
  for blk = 0, 255 do
    local t = {}
    local from = 0
    if blk == 0 then from = 1 end
    for j = from, 255 do t[#t + 1] = blk * 256 + j end
    local s = string.char(unpack(t))
    local _, n = string.gsub(s, pat, "")
    cnt = cnt + n
    h = (h * 31 + n) % 1000000007
  end
  return P.int(cnt) .. ":" .. P.int(h)
end

-- iteration order of pairs: string keys as they are, integer keys as digits, other numbers exactly
function P.order(t)
  local o = {}
  for k in pairs(t) do
    if type(k) == "number" then
      if k == math.floor(k) then o[#o + 1] = P.int(k) else o[#o + 1] = P.bits(k) end
    else
      o[#o + 1] = k
    end
  end
  return table.concat(o, ",")
end

-- records {k = key, i = index} sorted by key with a comparator; ties keep whatever order the sort algorithm gives
function P.sortk(keys, le)
  local t = {}
  for i = 1, #keys do t[i] = { k = keys[i], i = i } end
  if le then
    table.sort(t, function(a, b) return a.k <= b.k end)
  else
    table.sort(t, function(a, b) return a.k < b.k end)
  end
  local o = {}
  for i = 1, #t do o[i] = P.int(t[i].i) end
  return table.concat(o, ",")
end
