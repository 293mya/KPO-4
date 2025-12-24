#!/bin/bash

# Микросервисная система онлайн магазина
# Тестирование всех функциональных возможностей системы



API_URL="http://localhost:5100"
GATEWAY_HEALTH="$API_URL/health"

UNIQUE_ID=$(date +%s%N | md5sum | cut -c 1-8)
USER1="testuser1_${UNIQUE_ID}"
USER2="testuser2_${UNIQUE_ID}"

# Цвета для вывода
RED='\033[0;31m'
GREEN='\033[0;32m'
YELLOW='\033[1;33m'
NC='\033[0m' # No Color

# Счетчики
PASSED=0
FAILED=0

# Функция для вывода результатов
print_test() {
    if [ $1 -eq 0 ]; then
        echo -e "${GREEN}✓ $2${NC}"
        ((PASSED++))
    else
        echo -e "${RED}✗ $2${NC}"
        ((FAILED++))
    fi
}

print_header() {
    echo ""
    echo -e "${YELLOW}=== $1 ===${NC}"
    echo ""
}

# Ожидание готовности сервиса
wait_for_service() {
    echo "Ожидание готовности сервиса..."
    for i in {1..30}; do
        if curl -s "$GATEWAY_HEALTH" > /dev/null 2>&1; then
            echo -e "${GREEN}✓ Сервис готов${NC}"
            return 0
        fi
        echo "Попытка $i/30..."
        sleep 2
    done
    
    echo -e "${RED}✗ Сервис не ответил за 60 секунд${NC}"
    return 1
}

print_header "ИНФОРМАЦИЯ О ТЕСТОВОМ ЗАПУСКЕ"
echo -e "Уникальный ID запуска: ${YELLOW}${UNIQUE_ID}${NC}"
echo -e "Пользователь 1: ${YELLOW}${USER1}${NC}"
echo -e "Пользователь 2: ${YELLOW}${USER2}${NC}"

# 1. ПРОВЕРКА ДОСТУПНОСТИ СЕРВИСОВ
print_header "ПРОВЕРКА ДОСТУПНОСТИ СЕРВИСОВ"

if ! wait_for_service; then
    echo -e "${RED}Ошибка: API Gateway не доступен${NC}"
    exit 1
fi

# 2. ТЕСТИРОВАНИЕ PAYMENTS SERVICE
print_header "ТЕСТИРОВАНИЕ PAYMENTS SERVICE"

# Тест 1: Создание счета для пользователя 1
echo "Тест 1: Создание счета для пользователя $USER1"
RESPONSE=$(curl -s -w "\n%{http_code}" -X POST "$API_URL/payments/accounts" \
  -H "Content-Type: application/json" \
  -d "{\"userId\":\"$USER1\"}")
HTTP_CODE=$(echo "$RESPONSE" | tail -1)
BODY=$(echo "$RESPONSE" | head -1)
echo "Ответ: $BODY"

if [ "$HTTP_CODE" == "200" ] || [ "$HTTP_CODE" == "201" ]; then
    if echo "$BODY" | grep -q "$USER1"; then
        print_test 0 "Счет создан"
    else
        print_test 1 "Счет не создан"
    fi
else
    print_test 1 "Счет не создан (HTTP $HTTP_CODE)"
fi

# Тест 2: Проверка дублирования счета (должна быть ошибка 400)
echo ""
echo "Тест 2: Попытка создания дубликата счета (должна быть ошибка)"
RESPONSE=$(curl -s -w "\n%{http_code}" -X POST "$API_URL/payments/accounts" \
  -H "Content-Type: application/json" \
  -d "{\"userId\":\"$USER1\"}")
HTTP_CODE=$(echo "$RESPONSE" | tail -1)

if [ "$HTTP_CODE" == "400" ]; then
    print_test 0 "Система корректно отклонила дубликат"
else
    print_test 1 "Система не отклонила дубликат (HTTP $HTTP_CODE)"
fi

# Тест 3: Пополнение счета
echo ""
echo "Тест 3: Пополнение счета"
RESPONSE=$(curl -s -w "\n%{http_code}" -X POST "$API_URL/payments/accounts/$USER1/topup" \
  -H "Content-Type: application/json" \
  -d '{"amount":5000.00}')
HTTP_CODE=$(echo "$RESPONSE" | tail -1)
BODY=$(echo "$RESPONSE" | head -1)
echo "Ответ: $BODY"

if [ "$HTTP_CODE" == "200" ] || [ "$HTTP_CODE" == "201" ]; then
    if echo "$BODY" | grep -q "5000"; then
        print_test 0 "Счет пополнен на 5000"
    else
        print_test 1 "Ошибка пополнения счета"
    fi
else
    print_test 1 "Ошибка пополнения счета (HTTP $HTTP_CODE)"
fi

# Тест 4: Проверка баланса
echo ""
echo "Тест 4: Проверка баланса"
RESPONSE=$(curl -s "$API_URL/payments/accounts/$USER1/balance")
BALANCE=$(echo "$RESPONSE" | grep -o '"balance":[0-9.]*' | grep -o '[0-9.]*$')
echo "Баланс: $BALANCE"

if [ "$BALANCE" == "5000" ] || [ "$BALANCE" == "5000.00" ]; then
    print_test 0 "Баланс корректный (5000)"
else
    print_test 1 "Баланс некорректный (ожидалось 5000, получено $BALANCE)"
fi

# Тест 5: Создание второго счета
echo ""
echo "Тест 5: Создание второго счета для пользователя $USER2"
RESPONSE=$(curl -s -w "\n%{http_code}" -X POST "$API_URL/payments/accounts" \
  -H "Content-Type: application/json" \
  -d "{\"userId\":\"$USER2\"}")
HTTP_CODE=$(echo "$RESPONSE" | tail -1)

if [ "$HTTP_CODE" == "200" ] || [ "$HTTP_CODE" == "201" ]; then
    print_test 0 "Второй счет создан"
else
    print_test 1 "Ошибка создания второго счета (HTTP $HTTP_CODE)"
fi

# Тест 6: Пополнение второго счета
echo ""
echo "Тест 6: Пополнение второго счета"
RESPONSE=$(curl -s -w "\n%{http_code}" -X POST "$API_URL/payments/accounts/$USER2/topup" \
  -H "Content-Type: application/json" \
  -d '{"amount":1000.00}')
HTTP_CODE=$(echo "$RESPONSE" | tail -1)

if [ "$HTTP_CODE" == "200" ] || [ "$HTTP_CODE" == "201" ]; then
    print_test 0 "Второй счет пополнен"
else
    print_test 1 "Ошибка пополнения второго счета (HTTP $HTTP_CODE)"
fi

# 3. ТЕСТИРОВАНИЕ ORDERS SERVICE
print_header "ТЕСТИРОВАНИЕ ORDERS SERVICE"

# Тест 7: Создание заказа
echo "Тест 7: Создание заказа от $USER1"
ORDER_RESPONSE=$(curl -s -X POST "$API_URL/orders/create" \
  -H "Content-Type: application/json" \
  -d "{\"userId\":\"$USER1\",\"amount\":100.00,\"description\":\"Test Order 1\"}")
echo "Ответ: $ORDER_RESPONSE"

ORDER_ID=$(echo "$ORDER_RESPONSE" | grep -o '"id":"[^"]*"' | grep -o '"[^"]*"$' | tr -d '"')
echo "Order ID: $ORDER_ID"

if [ ! -z "$ORDER_ID" ]; then
    print_test 0 "Заказ создан ($ORDER_ID)"
else
    print_test 1 "Ошибка создания заказа"
fi

# Ожидание обработки заказа
echo ""
echo "Ожидание обработки заказа (3 сек)..."
sleep 3

# Тест 8: Проверка статуса заказа
echo ""
echo "Тест 8: Проверка статуса заказа после оплаты"
STATUS_RESPONSE=$(curl -s "$API_URL/orders/$ORDER_ID/status")
STATUS=$(echo "$STATUS_RESPONSE" | grep -o '"status":"[^"]*"' | grep -o '"[^"]*"$' | tr -d '"')
echo "Статус: $STATUS"

if [ "$STATUS" == "FINISHED" ]; then
    print_test 0 "Заказ успешно оплачен (статус: FINISHED)"
else
    print_test 1 "Заказ имеет статус: $STATUS (ожидалось FINISHED)"
fi

# Тест 9: Проверка баланса после оплаты
echo ""
echo "Тест 9: Проверка баланса после оплаты"
NEW_BALANCE=$(curl -s "$API_URL/payments/accounts/$USER1/balance" | grep -o '"balance":[0-9.]*' | grep -o '[0-9.]*$')
echo "Новый баланс: $NEW_BALANCE"

if [ "$NEW_BALANCE" == "4900" ] || [ "$NEW_BALANCE" == "4900.00" ]; then
    print_test 0 "Баланс уменьшился на 100 (было 5000, стало 4900)"
else
    print_test 1 "Баланс некорректный (ожидалось 4900, получено $NEW_BALANCE)"
fi

# Тест 10: Создание заказа на сумму больше баланса
echo ""
echo "Тест 10: Создание заказа на сумму больше баланса (тестирование отказа)"
FAILED_ORDER=$(curl -s -X POST "$API_URL/orders/create" \
  -H "Content-Type: application/json" \
  -d "{\"userId\":\"$USER1\",\"amount\":5000.00,\"description\":\"Expensive Item\"}")
FAILED_ORDER_ID=$(echo "$FAILED_ORDER" | grep -o '"id":"[^"]*"' | grep -o '"[^"]*"$' | tr -d '"')

sleep 2

FAILED_STATUS=$(curl -s "$API_URL/orders/$FAILED_ORDER_ID/status" | grep -o '"status":"[^"]*"' | grep -o '"[^"]*"$' | tr -d '"')
echo "Статус заказа: $FAILED_STATUS"

if [ "$FAILED_STATUS" == "CANCELLED" ]; then
    print_test 0 "Заказ корректно отклонен (статус: CANCELLED)"
else
    print_test 1 "Заказ имеет статус: $FAILED_STATUS (ожидалось CANCELLED)"
fi

# Тест 11: Баланс не изменился при отказе платежа
echo ""
echo "Тест 11: Баланс не изменился при отказе платежа"
CHECK_BALANCE=$(curl -s "$API_URL/payments/accounts/$USER1/balance" | grep -o '"balance":[0-9.]*' | grep -o '[0-9.]*$')
echo "Баланс остался: $CHECK_BALANCE"

if [ "$CHECK_BALANCE" == "4900" ] || [ "$CHECK_BALANCE" == "4900.00" ]; then
    print_test 0 "Баланс остался прежним при отказе платежа"
else
    print_test 1 "Баланс изменился при отказе платежа"
fi

# Тест 12: Список заказов пользователя
echo ""
echo "Тест 12: Получение списка заказов"
ORDERS=$(curl -s "$API_URL/orders/list/$USER1")
echo "Ответ: $ORDERS"
if echo "$ORDERS" | grep -q "id"; then
    print_test 0 "Список заказов получен"
else
    print_test 1 "Ошибка получения списка заказов"
fi

# 4. ТЕСТИРОВАНИЕ ИДЕМПОТЕНТНОСТИ
print_header "ТЕСТИРОВАНИЕ ИДЕМПОТЕНТНОСТИ"

echo "Тест 13: Успешный платеж пользователя с достаточным балансом"
GOOD_ORDER=$(curl -s -X POST "$API_URL/orders/create" \
  -H "Content-Type: application/json" \
  -d "{\"userId\":\"$USER2\",\"amount\":100.00,\"description\":\"Idempotent Test\"}")
GOOD_ORDER_ID=$(echo "$GOOD_ORDER" | grep -o '"id":"[^"]*"' | grep -o '"[^"]*"$' | tr -d '"')

sleep 3

GOOD_STATUS=$(curl -s "$API_URL/orders/$GOOD_ORDER_ID/status" | grep -o '"status":"[^"]*"' | grep -o '"[^"]*"$' | tr -d '"')

if [ "$GOOD_STATUS" == "FINISHED" ]; then
    print_test 0 "Платеж успешно обработан (FINISHED)"
else
    print_test 1 "Платеж не обработан, статус: $GOOD_STATUS"
fi

# 5. ИТОГОВЫЙ ОТЧЕТ
print_header "ИТОГОВЫЙ ОТЧЕТ"

TOTAL=$((PASSED + FAILED))

echo -e "Уникальный ID запуска: ${YELLOW}${UNIQUE_ID}${NC}"
echo -e "Пройдено тестов: ${GREEN}$PASSED${NC}"
echo -e "Не пройдено тестов: ${RED}$FAILED${NC}"
echo -e "Всего тестов: ${YELLOW}$TOTAL${NC}"
echo ""

if [ $FAILED -eq 0 ]; then
    echo -e "${GREEN}✓ Все тесты пройдены успешно!${NC}"
    exit 0
else
    echo -e "${RED}✗ Некоторые тесты не прошли${NC}"
    exit 1
fi
