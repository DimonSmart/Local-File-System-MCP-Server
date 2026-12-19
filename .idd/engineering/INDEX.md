# Engineering Rules Index

This index is a compact discovery projection for current Engineering Rules. Full rule documents are normative.

The `Rule` column contains stable `ENG-NNNN` identifiers only. Resolve each ID to exactly one current `.idd/engineering/ENG-NNNN.rule-*.md` file.

Next ID: ENG-0005

| Rule | Applicability | Applies when | Summary |
| --- | --- | --- | --- |
| ENG-0001 | Always | Every implementation change | Use the target .NET MCP stack |
| ENG-0002 | Conditional | Creating or modifying MCP tools or operation services | Keep MCP adapters thin and operations independently testable |
| ENG-0003 | Conditional | Modifying startup or services that consume the selected root | Provide the startup root through standard dependency injection |
| ENG-0004 | Always | Every implementation change | Avoid unnecessary layers and dependencies |
