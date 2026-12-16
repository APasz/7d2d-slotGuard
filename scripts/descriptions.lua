-- Use Pandoc's Markdown parser and writers, adapting only site-specific details.

local function repository_target(repository, target, image)
    if target:match("^[%a][%w+.-]*:") or target:match("^//") then
        return target
    end
    if target:sub(1, 1) == "#" then
        target = "README_PLAYER.md" .. target
    end
    local path, suffix = target:match("^([^?#]*)(.*)$")
    local parts = {}
    for part in path:gmatch("[^/]+") do
        if part == ".." then
            assert(#parts > 0, "Description link escapes the repository: " .. target)
            table.remove(parts)
        elseif part ~= "." then
            table.insert(parts, part)
        end
    end
    local route = image and "/raw/HEAD/" or "/blob/HEAD/"
    return repository .. route .. table.concat(parts, "/") .. suffix
end

local function row_inlines(row)
    local result = pandoc.Inlines({})
    for index, cell in ipairs(row.cells) do
        if index > 1 then
            result:extend({pandoc.Str(":"), pandoc.Space()})
        end
        local contents = pandoc.utils.blocks_to_inlines(cell.contents)
        if index == 1 then
            result:insert(pandoc.Strong(contents))
        else
            result:extend(contents)
        end
    end
    return result
end

local function nexus_table(element)
    -- Nexus has no table tags; retain the caption, headers and every data cell.
    local blocks = pandoc.Blocks(element.caption.long)
    for _, row in ipairs(element.head.rows) do
        blocks:insert(pandoc.Para(row_inlines(row)))
    end
    local items = {}
    local function append_rows(rows)
        for _, row in ipairs(rows) do
            table.insert(items, {pandoc.Plain(row_inlines(row))})
        end
    end
    for _, body in ipairs(element.bodies) do
        append_rows(body.head)
        append_rows(body.body)
    end
    append_rows(element.foot.rows)
    if #items > 0 then
        blocks:insert(pandoc.BulletList(items))
    end
    return blocks
end

function Pandoc(document)
    local repository = pandoc.utils.stringify(document.meta["repository-url"])
    assert(repository ~= "", "Missing repository-url metadata")
    document = document:walk({
        Link = function(element)
            element.target = repository_target(repository, element.target, false)
            return element
        end,
        Image = function(element)
            element.src = repository_target(repository, element.src, true)
            if FORMAT == "bbcode" then
                element.caption = pandoc.Inlines({})
                element.attr = pandoc.Attr()
            end
            return element
        end,
    })
    if FORMAT == "bbcode" then
        document = document:walk({
            Table = nexus_table,
            CodeBlock = function(element)
                -- Nexus accepts plain code tags without a language parameter.
                element.attr = pandoc.Attr()
                return element
            end,
        })
    end
    return document
end
