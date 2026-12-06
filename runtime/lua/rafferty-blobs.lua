-- Rafferty: loads fake payloads from the engine folder into named Lua globals,
-- so profiles can refer to them as blob=<name>. Fails loudly if any file is missing.

local files = {
	discord_fake    = "discord_voice.bin",
	game_fake       = "game_udp.bin",
	quic_4pda       = "quic_initial_4pda_to.bin",
	quic_5ka        = "quic_initial_5ka_ru.bin",
	quic_rutube     = "quic_initial_rutube_ru.bin",
	quic_steam      = "quic_initial_steamcommunity_com.bin",
	quic_tencent    = "quic_initial_tencent_com.bin",
	quic_google     = "quic_initial_www_google_com.bin",
	quic_google2    = "quic_initial_www_google_com_2.bin",
	quic_google3    = "quic_initial_www_google_com_3.bin",
	stun            = "stun.bin",
	stun2           = "stun2.bin",
	tls_4pda        = "tls_clienthello_4pda_to.bin",
	tls_google      = "tls_clienthello_www_google_com.bin",
	tls_google2     = "tls_clienthello_www_google_com_2.bin",
	tls_google3     = "tls_clienthello_www_google_com_3.bin",
	tls_sferum      = "tls_clienthello_www_sferum_ru.bin",
	tls_sochi_park  = "tls_clienthello_sochi_park.bin",
}

local dir = os.getenv("EXEDIR") or ""
if dir ~= "" and dir:sub(-1) ~= "/" then dir = dir .. "/" end

local missing = {}
for name, file in pairs(files) do
	local handle = io.open(dir .. file, "rb")
	local data = handle and handle:read("*a")
	if handle then handle:close() end
	if data and #data > 0 then
		_G[name] = data
	else
		missing[#missing + 1] = file
	end
end

if #missing > 0 then
	table.sort(missing)
	error("rafferty-blobs: missing fake payloads: " .. table.concat(missing, ", "), 0)
end
