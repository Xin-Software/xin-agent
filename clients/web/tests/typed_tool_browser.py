"""Ordinary typed tool composition through visible controls."""
def exercise(page, create, expect):
    def node(title):return page.locator('.drawflow-node').filter(has=page.get_by_text(title,exact=True))
    def route(label,target):
        box=page.locator('#inspect details').filter(has=page.locator('summary').filter(has_text=label+' →')).first
        if box.get_attribute("open") is None:box.locator('summary').first.click()
        box.get_by_label('Destination',exact=True).select_option(label=target)
    create('typed-tool-call','Typed object input and property output','Workflow Input and Return')
    entry=node('Workflow Input').get_attribute('data-row')
    page.get_by_role('button',name='Tool Call',exact=True).click()
    tool=node('Tool Call').get_attribute('data-row')
    page.get_by_label('Tool',exact=True).select_option('uppercase')
    node('Workflow Input').click();route('done','Tool Call')
    node('Tool Call').click();route('Done','Return')
    page.get_by_label('Tool arguments mode',exact=True).select_option('object')
    box=page.locator('#inspect details').filter(has=page.locator('summary').filter(has_text='text')).first
    if box.get_attribute("open") is None:box.locator('summary').first.click()
    page.get_by_label('text mode',exact=True).select_option('reference')
    box=page.locator('#inspect details').filter(has=page.get_by_label('text binding',exact=True)).first
    if box.get_attribute("open") is None:box.locator('summary').first.click()
    page.get_by_label('text binding',exact=True).select_option('ports.'+entry+'.done')
    node('Return').click()
    page.get_by_label('Return value binding',exact=True).select_option('ports.'+tool+'.Done.result')
    page.get_by_role('button',name='Publish',exact=True).click()
    expect(page.locator('#feedback')).to_contain_text('Published')
    editor=page.url
    page.reload();node('Tool Call').click()
    box=page.locator('#inspect details').filter(has=page.get_by_label('text binding',exact=True)).first
    if box.get_attribute("open") is None:box.locator('summary').first.click()
    expect(page.get_by_label('text binding',exact=True)).to_have_value('ports.'+entry+'.done')
    page.get_by_role('link',name='Sessions',exact=True).click()
    page.get_by_label('Published workflow').select_option('typed-tool-call')
    page.get_by_role('button',name='New session').click()
    page.get_by_label('Answer',exact=True).fill('typed example')
    page.get_by_role('button',name='Start workflow',exact=True).click()
    expect(page.locator('.turn').last).to_contain_text('TYPED EXAMPLE',timeout=15000)
    page.goto(editor);node('Return').click()
    page.get_by_label('Return value mode',exact=True).select_option('reference')
    # Whole-object assignment must be visibly incompatible with the String return.
    option=page.get_by_label('Return value binding',exact=True).locator('option[value="ports.'+tool+'.Done"]')
    expect(option).to_have_attribute("disabled", "")
    print('Typed tool arguments and structured property returns authored, persisted and executed without JSON editing.')
