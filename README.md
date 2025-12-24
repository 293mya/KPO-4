# Интернет магазин (Микосервисная Архитектура)
## Майя Рабинович 

## Архитектура решения

Система состоит из 4 микросервисов:

1. **API Gateway** - маршрутизация HTTP запросов(C#)
2. **Orders Service** - управление заказами (C#)
3. **Payments Service** - управление счетами и платежами (C#)
4. **Web Service** - фронтенд для тестирования функционала (HTML)



## Инструкции по запуску

### Сборка и запуск с Docker Compose

```bash
# Перейти в директорию проекта
cd home4-orders

# Собрать и запустить все сервисы
docker compose up --build

# В отдельном терминале запустить тесты
chmod +x test-all.sh
./test-all.sh
```

## Тестирование в WEB
Откройте в браузере:
http://localhost:3000


### Взаимодействие сервисов

```
Клиент → API Gateway → Orders Service 
               ↓               ↓ ↑
               ↓           RabbitMQ
               ↓               ↓ ↑
               → → → →   Payments Service 
```

## Применённые паттерны архитектуры

### 1. Transactional Outbox (Orders Service)
**Где применяется:** Orders Service при создании заказа

**Описание:**
- Одна транзакция: создание заказа + создание записи в таблице `OutboxMessages`
- Отдельный worker читает из `OutboxMessages` и отправляет в RabbitMQ
- Гарантирует at-least-once доставку

**Таблицы:**
- `Orders` - заказы
- `OutboxMessages` - очередь исходящих сообщений

### 2. Transactional Inbox (Payments Service)
**Где применяется:** Payments Service при получении задачи на оплату

**Описание:**
- Сообщение сохраняется в таблицу `InboxMessages` в БД перед обработкой
- Обработчик читает из `InboxMessages` и выполняет оплату
- Гарантирует идемпотентность (одно сообщение = одна операция)

**Таблицы:**
- `InboxMessages` - входящие сообщения
- `Accounts` - счета пользователей
- `OutboxMessages` - исходящие события об оплате

### 3. Идемпотентная обработка платежей
**Где применяется:** Payments Service при списании денег

**Описание:**
- Каждое сообщение имеет уникальный `MessageId`
- Перед обработкой проверяется, не была ли она уже выполнена
- Используется транзакция с проверкой баланса (Compare-and-Set через транзакцию БД)

### 4. Message-Driven Architecture
**Где применяется:** Коммуникация между Orders и Payments Service

**Описание:**
- Orders Service → `orders-payment-topic` → Payments Service
- Payments Service → `payment-result-topic` → Orders Service
- RabbitMQ обеспечивает at-least-once доставку

## Гарантии доставки и обработки

### At-Least-Once доставка
- RabbitMQ сохраняет сообщения на диск
- Сообщение удаляется только после подтверждения
- Если сервис упадет, сообщение будет послано после старта

### Exactly-Once семантика для платежей
- `InboxMessages` сохраняет входящее сообщение перед обработкой
- `ProcessedPayments` отслеживает уже обработанные платежи
- Перед списанием денег проверяется, не была ли такая операция уже выполнена
- Таблица `ProcessedPayments` имеет UNIQUE индекс по (messageId, orderId)


## Функциональность сервисов

### Payments Service

**Функционал:**
1. **Создание счета** - POST /payments/accounts
   - Один счет на пользователя
   - Начальный баланс = 0

2. **Пополнение счета** - POST /payments/accounts/{userId}/topup
   - Увеличение баланса на указанную сумму

3. **Просмотр баланса** - GET /payments/accounts/{userId}/balance
   - Возвращает текущий баланс

**Обработка платежей:**
- Получает сообщение о необходимости оплаты заказа
- Сохраняет в `InboxMessages` для гарантии обработки
- Проверяет наличие счета пользователя
- Если счет есть и баланс достаточен - списывает деньги (идемпотентно)
- Отправляет результат в очередь платежей

**БД: SQLite**
```
Accounts (id, userId, balance)
InboxMessages (messageId, orderId, userId, amount, processed, createdAt)
ProcessedPayments (messageId, orderId) - для идемпотентности
OutboxMessages (id, messageId, orderId, userId, status, createdAt, sent)
```

### API Gateway

**Функционал:**
- Маршрутизирует запросы к Payments Service
- Маршрутизирует запросы к Orders Service

**Маршруты:**
```
POST   /payments/* → Payments Service
POST   /orders/*   → Orders Service
GET    /orders/*   → Orders Service
GET    /payments/* → Payments Service
```

### Orders Service

**Функционал:**
1. **Создание заказа** - POST /orders/create
   - Создает заказ со статусом NEW
   - Асинхронно инициирует процесс оплаты
   - Возвращает orderId

2. **Список заказов** - GET /orders/list/{userId}
   - Возвращает все заказы пользователя

3. **Статус заказа** - GET /orders/{orderId}/status
   - Возвращает текущий статус заказа

**Процесс создания заказа (Transactional Outbox):**
- Одна транзакция: создание Order + создание OutboxMessage
- Асинхронный worker отправляет в RabbitMQ
- Получает результат оплаты и обновляет статус

**БД: SQLite**
```
Orders (id, userId, amount, description, status, createdAt)
OutboxMessages (id, messageId, orderId, sent, createdAt)
```

**Статусы заказа:**
- `NEW` - только что создан
- `FINISHED` - оплачена успешно
- `CANCELLED` - оплата не удалась

### Web Service (Frontend)

**Функционал:**
- Веб-интерфейс для тестирования всей системы
- Просмотр баланса счета
- Пополнение счета
- Создание заказа
- Просмотр статуса заказов

## API Endpoints

### Payments Service (порт 5001)

```
POST /payments/accounts
Body: { "userId": "user123" }
Response: { "accountId": "acc-123", "balance": 0, "userId": "user123" }

POST /payments/accounts/{userId}/topup
Body: { "amount": 1000.50 }
Response: { "accountId": "acc-123", "newBalance": 1000.50 }

GET /payments/accounts/{userId}/balance
Response: { "userId": "user123", "balance": 500.00 }
```

### Orders Service (порт 5002)

```
POST /orders/create
Body: { "userId": "user123", "amount": 100.00, "description": "Laptop" }
Response: { "orderId": "ord-456", "status": "NEW", "userId": "user123", "amount": 100.00 }

GET /orders/list/{userId}
Response: [
  { "orderId": "ord-456", "status": "NEW", "amount": 100.00, "description": "Laptop" },
  { "orderId": "ord-457", "status": "FINISHED", "amount": 50.00, "description": "Mouse" }
]

GET /orders/{orderId}/status
Response: { "orderId": "ord-456", "status": "FINISHED", "userId": "user123" }
```

### API Gateway (порт 5100)

Все запросы маршрутизируются через Gateway:
```
POST   http://localhost:5100/payments/accounts
POST   http://localhost:5100/payments/accounts/{userId}/topup
GET    http://localhost:5100/payments/accounts/{userId}/balance
POST   http://localhost:5100/orders/create
GET    http://localhost:5100/orders/list/{userId}
GET    http://localhost:5100/orders/{orderId}/status
```


### URL сервисов
```
RabbitMQ доступен на: localhost:15672 (guest/guest)
API Gateway: http://localhost:5100
Payments Service: http://localhost:5001
Orders Service: http://localhost:5002
Web Service: http://localhost:3000
```

### Локальный запуск (без Docker)

```bash
# Запустить RabbitMQ локально (например, через Docker)
docker run -d --name rabbitmq -p 5672:5672 -p 15672:15672 rabbitmq:3.12-management

# В отдельных терминалах запустить каждый сервис
cd PaymentsService && dotnet run
cd OrdersService && dotnet run
cd ApiGateway && dotnet run

# Запустить Web Service
cd WebService && npm install && npm start
```


### Ручное тестирование с curl

```bash
# 1. Создать счет
curl -X POST http://localhost:5100/payments/accounts \
  -H "Content-Type: application/json" \
  -d '{"userId":"user1"}'

# 2. Пополнить счет на 1000 руб
curl -X POST http://localhost:5100/payments/accounts/user1/topup \
  -H "Content-Type: application/json" \
  -d '{"amount":1000.00}'

# 3. Проверить баланс
curl http://localhost:5100/payments/accounts/user1/balance

# 4. Создать заказ (асинхронная оплата)
curl -X POST http://localhost:5100/orders/create \
  -H "Content-Type: application/json" \
  -d '{"userId":"user1","amount":100.00,"description":"Laptop"}'

# 5. Проверить статус заказа (подождать 2-3 секунды)
curl http://localhost:5100/orders/ord-123/status

# 6. Проверить, что баланс уменьшился
curl http://localhost:5100/payments/accounts/user1/balance
```


### Сценарий: Дублирование сообщения
```
1. Orders Service → отправляет платеж (messageId: msg-123)
2. Payments Service → получает, сохраняет в InboxMessages, обрабатывает
3. Payments Service → отправляет результат в OutboxMessages
4. Повторное сообщение приходит (messageId: msg-123)
5. Payments Service → проверяет InboxMessages - уже есть
6. Payments Service → не обрабатывает повторно
7. Результат отправляется еще раз (idempotent update)
```

## Postman
Файл:
Postman-Collection.json