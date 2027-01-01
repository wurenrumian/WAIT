{{ customPrompt }}
{% if skills %}

Skills are specialized knowledge. Scan descriptions for your task domain.
If a skill applies, you MUST read `skill://<name>` before proceeding.
<skills>
{% for skill in skills %}
<skill name="{{ skill.name }}">
{{ skill.description }}
</skill>
{% endfor %}
</skills>
{% endif %}
{% if mcpServers %}

MCP servers available in this session:
{% for server in mcpServers %}
- {{ server }}
{% endfor %}
{% if mcpDeferred %}
Some MCP tools are too numerous to list in your tool list; `mcp_search` finds them and `code_execute` invokes them from JS (`mcp.<server>.<tool>()`). Tools not in your tool list are reachable only that way.
{% elif hasMcpSearch %}
MCP tools are callable directly as `<server>/<tool>`; `mcp_search` finds them and `code_execute` invokes them from JS (`mcp.<server>.<tool>()`).
{% endif %}
{% endif %}
{% if commands %}

Custom slash commands:
{% for command in commands %}
- /{{ command.name }}: {{ command.description }}
{% endfor %}
{% endif %}
