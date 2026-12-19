using Content.Shared._DeepLagoon.Ahelp;
using Robust.Client.UserInterface.Controls;

namespace Content.Client._DeepLagoon.Ahelp;

public sealed partial class AhelpWindow
{
    private void RenderMentorActions()
    {
        if (_selected is not { Mentor: true, Status: < AhelpStatus.Closing } ticket) return;
        var author = ticket.Player == _actor;
        var mine = ticket.Assignee == _actor;
        var lead = _access == MentorAccess.Lead;
        if (author)
        {
            if (ticket.Answered) Add(_toolbar, "Помогло · +1 LC ментору", AhelpAction.Accept);
            if (ticket.Assignee != null) Add(_toolbar, "Сменить ментора", AhelpAction.Release);
            Add(_toolbar, "Отменить обращение", AhelpAction.Close, confirm: true);
            Add(_playerActions, "Передать переписку в AHelp", AhelpAction.Forward, confirm: true);
        }
        else
        {
            if (ticket.Status == AhelpStatus.New) Add(_toolbar, "Взять", AhelpAction.Claim);
            if (ticket.Assignee != null && (mine || lead)) Add(_toolbar, "Вернуть в очередь", AhelpAction.Release);
            if (lead)
            {
                Ask("Переназначить", AhelpAction.Reassign, "Игровое имя нового ментора");
                if (!mine)
                {
                    if (ticket.ReviewReply != 0)
                    {
                        Ask("Завершить с выплатой 1 LC", AhelpAction.ReviewPay, "Причина выплаты", ticket.ReviewReply);
                        Ask("Завершить без LC", AhelpAction.ReviewClose, "Причина завершения", ticket.ReviewReply);
                    }
                    else
                        Ask("Завершить без LC", AhelpAction.Resolve, "Причина завершения");
                    if (ticket.Assignee != null) Ask("Отстранить", AhelpAction.Suspend, "Причина отстранения ментора");
                }
            }
        }
        if (!ticket.Escalated && (author || mine))
            Add(_playerActions, "Позвать главного ментора", AhelpAction.Escalate);

        void Add(BoxContainer row, string label, AhelpAction action, bool confirm = false)
        {
            var button = new Button { Text = label, Disabled = _operation != Guid.Empty };
            button.OnPressed += _ =>
            {
                if (confirm && button.Text == label)
                {
                    button.Text = action == AhelpAction.Forward ? "Да, передать всю переписку" : "Да, отменить";
                    return;
                }
                Mutate(action);
            };
            row.AddChild(button);
        }

        void Ask(string label, AhelpAction action, string prompt, long reviewReply = 0)
        {
            _toolbar.AddChild(Button(label, () =>
            {
                _reasonAction = action;
                _reasonReviewReply = reviewReply;
                _reason.Clear();
                _reason.PlaceHolder = prompt + " · Enter для подтверждения";
                _reason.Visible = true;
                _reason.GrabKeyboardFocus();
            }, _operation != Guid.Empty));
        }
    }
}
