#include "starrupture_chat_sender.h"

#include <iostream>
#include <stdexcept>

namespace
{
void Expect(bool condition, const char* message)
{
    if (!condition) throw std::runtime_error(message);
}
}

int main()
{
    try
    {
        Expect(TakaroChatSenderName("Server") == "Server", "plain name changed");
        Expect(TakaroChatSenderName("  ") == "Takaro", "blank name not replaced");
        Expect(TakaroChatSenderName("<Player_0>Ad</>") == "Player_0Ad/", "name can open a style tag");
        Expect(TakaroEscapeChatText("a </> b & <c>") == "a &lt;/&gt; b &amp; &lt;c&gt;", "markup not escaped");
        Expect(TakaroEscapeChatText("Welcome back!") == "Welcome back!", "plain text changed");
        TakaroChatQueue queue;
        const auto start = TakaroChatQueue::Clock::now();
        queue.Add("Takaro", "first", start);
        queue.Add("Takaro", "second", start + std::chrono::minutes(2));
        Expect(queue.Next(start)->body == "first", "queue lost its order");
        Expect(queue.Next(start + std::chrono::minutes(6))->body == "second", "an old line was kept");
        queue.Pop();
        Expect(!queue.Next(start), "popped line still there");
        for (size_t i = 0; i <= TakaroChatQueue::kMaxLines; ++i) queue.Add("Takaro", std::to_string(i), start);
        Expect(queue.Next(start)->body == "1", "queue is not bounded");
        std::cout << "PASS: starrupture_chat_sender_test\n";
        return 0;
    }
    catch (const std::exception& error)
    {
        std::cerr << "FAIL: " << error.what() << '\n';
        return 1;
    }
}
