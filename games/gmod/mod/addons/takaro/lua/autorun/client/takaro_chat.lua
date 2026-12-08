-- Sent to players by the server like every addon's client code. Shows a line from Takaro in the chat box, in colour.
net.Receive("takaro_chat", function()
	local color, sender, text = net.ReadColor(false), net.ReadString(), net.ReadString()
	chat.AddText(color, sender, color_white, ": " .. text)
end)
